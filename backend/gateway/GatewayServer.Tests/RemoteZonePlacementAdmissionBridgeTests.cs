using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class RemoteZonePlacementAdmissionBridgeTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";
    private const string Zone = "00000000-0000-0000-0000-000000000013";

    [Theory]
    [InlineData("Busy")]
    [InlineData("Unavailable")]
    [InlineData("Canceled")]
    public async Task PrepareRetryableFailure_RetriesOnlyPrepareWithTheFrozenUuid(string failure)
    {
        var transport = new ScriptedTransport();
        transport.PrepareOutcomes.Enqueue(failure); transport.PrepareOutcomes.Enqueue("Ok");
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        RemoteProgressConsumer consumer = Consumer();
        (RemoteZonePlacementAttempt first, RemoteZonePlacementCompletion failed) = await Start(bridge, consumer);
        Assert.Equal(failure, failed.Outcome); bridge.ReleaseCompletion(failed);
        (RemoteZonePlacementAttempt retry, RemoteZonePlacementCompletion prepared) = await Start(bridge, consumer);
        Assert.Equal(RemoteZonePlacementOperation.Prepare, retry.Operation); Assert.Equal(first.PlacementId, retry.PlacementId);
        Assert.Equal("Ok", prepared.Outcome); bridge.ReleaseCompletion(prepared);
        Assert.Equal(["Prepare", "Prepare"], transport.Operations);
    }

    [Theory]
    [InlineData("Busy")]
    [InlineData("Unavailable")]
    [InlineData("Canceled")]
    public async Task PrepareOk_ActivateRetryableFailure_RetriesOnlyActivateWithSameUuidAndFreshCredential(string failure)
    {
        var transport = new ScriptedTransport();
        transport.ActivateOutcomes.Enqueue(failure);
        transport.ActivateOutcomes.Enqueue("Ok");
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport, 1);
        RemoteProgressConsumer first = Consumer();
        RemoteZonePlacementAttempt prepare = await StartAndRelease(bridge, first);
        Assert.Equal(RemoteZonePlacementOperation.Prepare, prepare.Operation);
        RemoteProgressConsumer fresh = first with { ConsumerEpoch = 4, ConsumerClaimId = "00000000-0000-0000-0000-000000000022", GatewayInstanceId = "gateway-b", RoutingOwnerFencingToken = 8 };
        RemoteZonePlacementAttempt failedActivate = await StartAndRelease(bridge, fresh);
        Assert.Equal(RemoteZonePlacementOperation.Activate, failedActivate.Operation);
        Assert.Equal(prepare.PlacementId, failedActivate.PlacementId);
        (RemoteZonePlacementAttempt retry, RemoteZonePlacementCompletion success) = await Start(bridge, fresh);
        Assert.Equal(RemoteZonePlacementOperation.Activate, retry.Operation);
        Assert.Equal(prepare.PlacementId, retry.PlacementId);
        Assert.True(success.IsReady);
        Assert.True(bridge.TryAccept(success));
        Assert.Equal(["Prepare", "Activate", "Activate"], transport.Operations);
        AssertConsumer(transport.Requests.Last(), fresh);
        bridge.ReleaseCompletion(success);
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState state, out string? retained));
        Assert.Equal(RemoteZonePlacementState.AwaitZoneReady, state);
        Assert.Equal(prepare.PlacementId, retained);
    }

    [Fact]
    public async Task KnownActivateReject_CancelsWithCurrentCredential_AndAmbiguousCancelHoldsUuid()
    {
        var transport = new ScriptedTransport();
        transport.ActivateOutcomes.Enqueue("InvalidPlacement");
        transport.CancelOutcomes.Enqueue("Unavailable");
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        RemoteProgressConsumer first = Consumer();
        RemoteZonePlacementAttempt prepare = await StartAndRelease(bridge, first);
        RemoteProgressConsumer fresh = first with { ConsumerEpoch = 4, ConsumerClaimId = "00000000-0000-0000-0000-000000000023", GatewayInstanceId = "gateway-b", RoutingOwnerFencingToken = 8 };
        await StartAndRelease(bridge, fresh);
        (RemoteZonePlacementAttempt cancel, RemoteZonePlacementCompletion cancelCompletion) = await Start(bridge, fresh);
        Assert.Equal(RemoteZonePlacementOperation.CancelPrepared, cancel.Operation);
        Assert.Equal(prepare.PlacementId, cancel.PlacementId);
        AssertConsumer(transport.Cancels.Single(), fresh);
        Assert.Equal(prepare.PlacementId, transport.Cancels.Single().PlacementId);
        bridge.ReleaseCompletion(cancelCompletion);
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState state, out string? retained));
        Assert.Equal(RemoteZonePlacementState.RecoveryRequired, state);
        Assert.Equal(prepare.PlacementId, retained);
        Assert.False(bridge.TryCreateAttempt(fresh, Zone, 9, "forest", false, out _));
    }

    [Fact]
    public async Task ActivateOk_RetainsUuidBeforeAndAfterCompletionRelease_AndAcceptsSameAuthCredentialRefresh()
    {
        var transport = new ScriptedTransport();
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        RemoteProgressConsumer old = Consumer();
        RemoteZonePlacementAttempt prepare = await StartAndRelease(bridge, old);
        RemoteZonePlacementConsumerAssertions(prepare, old);
        (RemoteZonePlacementAttempt activate, RemoteZonePlacementCompletion completion) = await Start(bridge, old);
        Assert.True(completion.IsReady);
        bridge.Forget(old);
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState beforeRelease, out string? idBefore));
        Assert.Equal(RemoteZonePlacementState.AwaitZoneReady, beforeRelease);
        bridge.ReleaseCompletion(completion);
        bridge.Forget(old);
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState afterRelease, out string? idAfter));
        Assert.Equal(RemoteZonePlacementState.AwaitZoneReady, afterRelease);
        Assert.Equal(prepare.PlacementId, idBefore); Assert.Equal(idBefore, idAfter);
        RemoteProgressConsumer fresh = old with { ConsumerEpoch = 4, ConsumerClaimId = "00000000-0000-0000-0000-000000000024", GatewayInstanceId = "gateway-b", RoutingOwnerFencingToken = 8 };
        Assert.False(bridge.TryCreateAttempt(fresh, Zone, 9, "forest", false, out _));
        Assert.True(bridge.TryGetState(Auth, out _, out string? updated));
        Assert.Equal(prepare.PlacementId, updated);
        Assert.True(bridge.TryMarkZoneReady(activate));
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState active, out _));
        Assert.Equal(RemoteZonePlacementState.Active, active);
    }

    [Fact]
    public void CrossIdentityOrZoneDoesNotIssueHttpOrChangeTheFrozenEntry()
    {
        var transport = new ScriptedTransport();
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        RemoteProgressConsumer owner = Consumer();
        Assert.True(bridge.TryCreateAttempt(owner, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? first));
        Assert.False(bridge.TryCreateAttempt(owner with { UserId = "bob" }, Zone, 9, "forest", false, out _));
        Assert.False(bridge.TryCreateAttempt(owner with { SessionEpoch = 4 }, Zone, 9, "forest", false, out _));
        Assert.False(bridge.TryCreateAttempt(owner, "00000000-0000-0000-0000-000000000099", 9, "forest", false, out _));
        Assert.False(bridge.TryCreateAttempt(owner, Zone, 10, "forest", false, out _));
        Assert.Empty(transport.Operations);
        Assert.Equal(RemoteZonePlacementOperation.Prepare, first!.Operation);
    }

    [Fact]
    public async Task OnlyExplicitCleanedZeroEventsProofCanCloseFinalSequenceZero()
    {
        var transport = new ScriptedTransport();
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        RemoteProgressConsumer consumer = Consumer();
        await StartAndRelease(bridge, consumer);
        (RemoteZonePlacementAttempt activate, RemoteZonePlacementCompletion activated) = await Start(bridge, consumer);
        bridge.ReleaseCompletion(activated);
        Assert.False(bridge.TryBeginCleanedZeroEventsClose(consumer, Zone, 9, "forest",
            new(false, true, true, false, false, false), out _));
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState recovery, out string? retained));
        Assert.Equal(RemoteZonePlacementState.RecoveryRequired, recovery);
        Assert.NotNull(retained); Assert.Empty(transport.Closes);

        var cleanTransport = new ScriptedTransport();
        using var cleanBridge = new RemoteZonePlacementAdmissionBridge(cleanTransport);
        await StartAndRelease(cleanBridge, consumer);
        (RemoteZonePlacementAttempt cleanActivate, RemoteZonePlacementCompletion cleanActivated) = await Start(cleanBridge, consumer);
        cleanBridge.ReleaseCompletion(cleanActivated);
        Assert.True(cleanBridge.TryMarkZoneReady(cleanActivate));
        Assert.True(cleanBridge.TryBeginCleanedZeroEventsClose(consumer, Zone, 9, "forest", new(true, true, true, false, false, false), out RemoteZonePlacementAttempt? close));
        Assert.Equal(RemoteZonePlacementOperation.CloseZeroEvents, close!.Operation);
        Assert.True(cleanBridge.TryBegin(close, default));
        RemoteZonePlacementCompletion closed = await WaitAsync(cleanBridge);
        Assert.Equal("Ok", closed.Outcome);
        Assert.Equal(0, cleanTransport.Closes.Single().FinalSequence);
        cleanBridge.ReleaseCompletion(closed);
        Assert.True(cleanBridge.TryGetState(Auth, out RemoteZonePlacementState receiptPending, out _));
        Assert.Equal(RemoteZonePlacementState.CloseSucceededAwaitReceipt, receiptPending);
        Assert.True(cleanBridge.TryRetireCleanedZeroEventsClose(close));
        Assert.False(cleanBridge.TryGetState(Auth, out _, out _));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task UnknownStorageExistingJournalOrUnknownCleanupHoldThePlacement(bool storageUnknown, bool existingJournal, bool cleanupUnknown)
    {
        var transport = new ScriptedTransport();
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        RemoteProgressConsumer consumer = Consumer();
        await StartAndRelease(bridge, consumer);
        (_, RemoteZonePlacementCompletion completion) = await Start(bridge, consumer);
        bridge.ReleaseCompletion(completion);
        Assert.False(bridge.TryBeginCleanedZeroEventsClose(consumer, Zone, 9, "forest",
            new(true, true, true, storageUnknown, existingJournal, cleanupUnknown), out _));
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState state, out string? placement));
        Assert.Equal(RemoteZonePlacementState.RecoveryRequired, state); Assert.NotNull(placement); Assert.Empty(transport.Closes);
    }

    [Theory]
    [InlineData("Busy")]
    [InlineData("Unavailable")]
    [InlineData("Canceled")]
    public async Task CleanCloseRetryableFailureRetainsUuidUntilExactReceiptRetiresIt(string outcome)
    {
        var transport = new ScriptedTransport(); transport.CloseOutcomes.Enqueue(outcome); transport.CloseOutcomes.Enqueue("Ok");
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        RemoteProgressConsumer original = Consumer(); await StartAndRelease(bridge, original);
        (RemoteZonePlacementAttempt activate, RemoteZonePlacementCompletion activation) = await Start(bridge, original);
        bridge.ReleaseCompletion(activation); Assert.True(bridge.TryMarkZoneReady(activate));
        RemoteProgressConsumer fresh = original with { ConsumerEpoch = 4, ConsumerClaimId = "00000000-0000-0000-0000-000000000055", GatewayInstanceId = "gateway-fresh", RoutingOwnerFencingToken = 9 };
        Assert.True(bridge.TryBeginCleanedZeroEventsClose(fresh, Zone, 9, "forest", new(true, true, true, false, false, false), out RemoteZonePlacementAttempt? first));
        RemoteZonePlacementAttempt firstAttempt = first!;
        Assert.True(bridge.TryBegin(firstAttempt, default)); RemoteZonePlacementCompletion failed = await WaitAsync(bridge); Assert.Equal(outcome, failed.Outcome); bridge.ReleaseCompletion(failed);
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState retryPending, out string? retained)); Assert.Equal(RemoteZonePlacementState.CloseZeroEventPending, retryPending);
        Assert.True(bridge.TryCreateAttempt(fresh, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? retry)); Assert.Equal(firstAttempt.PlacementId, retry!.PlacementId); Assert.True(bridge.TryBegin(retry, default));
        RemoteZonePlacementCompletion closed = await WaitAsync(bridge); Assert.Equal("Ok", closed.Outcome); bridge.ReleaseCompletion(closed);
        Assert.True(bridge.TryGetState(Auth, out RemoteZonePlacementState waitingReceipt, out string? same)); Assert.Equal(RemoteZonePlacementState.CloseSucceededAwaitReceipt, waitingReceipt); Assert.Equal(retained, same);
        Assert.True(bridge.TryRetireCleanedZeroEventsClose(retry)); Assert.False(bridge.TryGetState(Auth, out _, out _));
        Assert.Equal(2, transport.Closes.Count); Assert.All(transport.Closes, close => Assert.Equal(firstAttempt.PlacementId, close.Placement.PlacementId)); AssertConsumer(transport.Closes.Last().Placement, fresh);
    }

    [Theory]
    [InlineData("Busy")]
    [InlineData("Unavailable")]
    [InlineData("Canceled")]
    public async Task NormalCloseFreezesFinalSequenceAndCreatesProofOnlyAfterStrictOkAndExactReceipt(string outcome)
    {
        var transport = new ScriptedTransport();
        transport.CloseOutcomes.Enqueue(outcome); transport.CloseOutcomes.Enqueue("Ok");
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        RemoteProgressConsumer original = Consumer();
        await StartAndRelease(bridge, original);
        (RemoteZonePlacementAttempt activate, RemoteZonePlacementCompletion activation) = await Start(bridge, original);
        bridge.ReleaseCompletion(activation); Assert.True(bridge.TryMarkZoneReady(activate));
        Assert.Equal(0, bridge.PendingEntries);
        RemoteProgressConsumer drain = original with { ConsumerEpoch = 4, ConsumerClaimId = "00000000-0000-0000-0000-000000000066" };

        Assert.True(bridge.TryBeginNormalClose(drain, Zone, 9, "forest", 73, out RemoteZonePlacementAttempt? first));
        Assert.Equal(1, bridge.PendingEntries);
        Assert.Equal(73, first!.FinalEventSequence);
        Assert.True(bridge.TryBegin(first, default));
        RemoteZonePlacementCompletion failed = await WaitAsync(bridge); Assert.Equal(outcome, failed.Outcome); bridge.ReleaseCompletion(failed);
        Assert.True(bridge.TryCreateAttempt(drain, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? retry));
        Assert.Equal((first.PlacementId, first.FinalEventSequence), (retry!.PlacementId, retry.FinalEventSequence));
        Assert.True(bridge.TryBegin(retry, default));
        RemoteZonePlacementCompletion closed = await WaitAsync(bridge); Assert.Equal("Ok", closed.Outcome); bridge.ReleaseCompletion(closed);
        Assert.False(bridge.TryRetireNormalClose(retry, 74, "00000000-0000-0000-0000-000000000077", out _));
        Assert.False(bridge.TryRetireNormalClose(retry, 73, "not-canonical", out _));
        Assert.True(bridge.TryRetireNormalClose(retry, 73, "00000000-0000-0000-0000-000000000077", out RemoteZonePlacementAdmissionBridge.RetiredProof? proof));
        Assert.Equal(0, bridge.PendingEntries);
        using (proof!)
        {
            Assert.True(proof.IsCurrent); Assert.Equal(retry, proof.CloseAttempt); Assert.Equal(73, proof.FinalEventSequence);
            Assert.Equal("00000000-0000-0000-0000-000000000077", proof.ReceiptId);
        }
        Assert.False(proof.IsCurrent);
        Assert.False(bridge.TryGetState(Auth, out _, out _));
        Assert.Equal([73L, 73L], transport.Closes.Select(close => close.FinalSequence));
        Assert.All(transport.Closes, close => AssertConsumer(close.Placement, drain));
    }

    [Fact]
    public async Task TransferAdoptionMakesNormalCloseFollowTheLatestPlacementAcrossMpAndBackToPp()
    {
        const string mpZone = "00000000-0000-0000-0000-000000000081";
        RemoteProgressConsumer consumer = Consumer();

        using (var mpBridge = new RemoteZonePlacementAdmissionBridge(new ScriptedTransport()))
        {
            RemoteZonePlacementAttempt initial = await ActivateInitial(mpBridge, consumer);
            ZoneAdmissionCommitted2Packet source = Commit(consumer, initial.PlacementId, Zone, "forest", 9,
                "00000000-0000-0000-0000-000000000082", "Initial", string.Empty);
            ZoneAdmissionCommitted2Packet mp = Commit(consumer, "00000000-0000-0000-0000-000000000083", mpZone, "mountain", 10,
                "00000000-0000-0000-0000-000000000084", "Transfer", "00000000-0000-0000-0000-000000000085");
            ZoneAdmissionCommitted2Packet wrongSource = Commit(consumer, "00000000-0000-0000-0000-000000000086", Zone, "forest", 9,
                source.AdmissionAttemptId, "Initial", string.Empty);
            ZoneAdmissionCommitted2Packet samePlacement = Commit(consumer, source.PlacementId, mpZone, "mountain", 10,
                mp.AdmissionAttemptId, "Transfer", mp.TransferId);
            ZoneAdmissionCommitted2Packet differentSession = Commit(consumer, mp.PlacementId, mpZone, "mountain", 10,
                mp.AdmissionAttemptId, "Transfer", mp.TransferId);
            differentSession.SessionId = "different-session";
            Assert.False(mpBridge.TryAdoptTransferredActive(consumer, wrongSource, mp));
            Assert.False(mpBridge.TryAdoptTransferredActive(consumer with { ConsumerEpoch = 4 }, source, mp));
            Assert.False(mpBridge.TryAdoptTransferredActive(consumer, source, samePlacement));
            Assert.False(mpBridge.TryAdoptTransferredActive(consumer, source, differentSession));
            Assert.True(mpBridge.TryGetState(Auth, out RemoteZonePlacementState unchanged, out string? initialPlacement));
            Assert.Equal(RemoteZonePlacementState.Active, unchanged);
            Assert.Equal(initial.PlacementId, initialPlacement);

            Assert.True(mpBridge.TryAdoptTransferredActive(consumer, source, mp));
            Assert.False(mpBridge.TryAdoptTransferredActive(consumer, source, mp));
            Assert.True(mpBridge.TryBeginNormalClose(consumer, mp.ZoneId, mp.ZoneGeneration, mp.ZoneName, 1,
                out RemoteZonePlacementAttempt? mpClose));
            ZoneAdmissionCommitted2Packet blockedDestination = Commit(consumer, "00000000-0000-0000-0000-00000000008e", Zone, "forest", 9,
                "00000000-0000-0000-0000-00000000008f", "Transfer", "00000000-0000-0000-0000-000000000090");
            Assert.False(mpBridge.TryAdoptTransferredActive(consumer, mp, blockedDestination));
            Assert.Equal(mp.PlacementId, mpClose!.PlacementId);
            Assert.Equal(mp.ZoneId, mpClose.ZoneManagerId);
        }

        using (var roundTripBridge = new RemoteZonePlacementAdmissionBridge(new ScriptedTransport()))
        {
            RemoteZonePlacementAttempt initial = await ActivateInitial(roundTripBridge, consumer);
            ZoneAdmissionCommitted2Packet source = Commit(consumer, initial.PlacementId, Zone, "forest", 9,
                "00000000-0000-0000-0000-000000000087", "Initial", string.Empty);
            ZoneAdmissionCommitted2Packet mp = Commit(consumer, "00000000-0000-0000-0000-000000000088", mpZone, "mountain", 10,
                "00000000-0000-0000-0000-000000000089", "Transfer", "00000000-0000-0000-0000-00000000008a");
            ZoneAdmissionCommitted2Packet returnedPp = Commit(consumer, "00000000-0000-0000-0000-00000000008b", Zone, "forest", 9,
                "00000000-0000-0000-0000-00000000008c", "Transfer", "00000000-0000-0000-0000-00000000008d");
            Assert.True(roundTripBridge.TryAdoptTransferredActive(consumer, source, mp));
            Assert.True(roundTripBridge.TryAdoptTransferredActive(consumer, mp, returnedPp));
            Assert.True(roundTripBridge.TryBeginNormalClose(consumer, returnedPp.ZoneId, returnedPp.ZoneGeneration,
                returnedPp.ZoneName, 1, out RemoteZonePlacementAttempt? ppClose));
            Assert.Equal(returnedPp.PlacementId, ppClose!.PlacementId);
            Assert.NotEqual(initial.PlacementId, ppClose.PlacementId);
        }

        var blockingTransport = new CloseBlockingTransport();
        using (var inFlightBridge = new RemoteZonePlacementAdmissionBridge(blockingTransport))
        {
            RemoteZonePlacementAttempt initial = await ActivateInitial(inFlightBridge, consumer);
            ZoneAdmissionCommitted2Packet source = Commit(consumer, initial.PlacementId, Zone, "forest", 9,
                "00000000-0000-0000-0000-000000000091", "Initial", string.Empty);
            ZoneAdmissionCommitted2Packet mp = Commit(consumer, "00000000-0000-0000-0000-000000000092", mpZone, "mountain", 10,
                "00000000-0000-0000-0000-000000000093", "Transfer", "00000000-0000-0000-0000-000000000094");
            Assert.True(inFlightBridge.TryBeginNormalClose(consumer, source.ZoneId, source.ZoneGeneration, source.ZoneName, 1,
                out RemoteZonePlacementAttempt? close));
            Assert.True(inFlightBridge.TryBegin(close!, default));
            await blockingTransport.CloseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(inFlightBridge.TryAdoptTransferredActive(consumer, source, mp));
            blockingTransport.CloseRelease.SetResult(Response("Ok", close!.PlacementId));
            inFlightBridge.ReleaseCompletion(await WaitAsync(inFlightBridge));
        }

        var disposedBridge = new RemoteZonePlacementAdmissionBridge(new ScriptedTransport());
        RemoteZonePlacementAttempt disposedInitial = await ActivateInitial(disposedBridge, consumer);
        ZoneAdmissionCommitted2Packet disposedSource = Commit(consumer, disposedInitial.PlacementId, Zone, "forest", 9,
            "00000000-0000-0000-0000-000000000095", "Initial", string.Empty);
        ZoneAdmissionCommitted2Packet disposedDestination = Commit(consumer, "00000000-0000-0000-0000-000000000096", mpZone, "mountain", 10,
            "00000000-0000-0000-0000-000000000097", "Transfer", "00000000-0000-0000-0000-000000000098");
        disposedBridge.Dispose();
        Assert.False(disposedBridge.TryAdoptTransferredActive(consumer, disposedSource, disposedDestination));
    }

    [Fact]
    public async Task PendingBudgetIsChargedAndReleasedByExactStateTransitionsWithoutCappingActiveEntries()
    {
        var transport = new RefreshBlockingTransport();
        using var bridge = new RemoteZonePlacementAdmissionBridge(transport, 1);
        RemoteProgressConsumer active = Consumer();
        Assert.Equal(0, bridge.PendingEntries);
        await StartAndRelease(bridge, active);
        Assert.Equal(1, bridge.PendingEntries);
        (RemoteZonePlacementAttempt activate, RemoteZonePlacementCompletion activated) = await Start(bridge, active);
        Assert.Equal(0, bridge.PendingEntries);
        bridge.ReleaseCompletion(activated);
        Assert.True(bridge.TryMarkZoneReady(activate));
        Assert.Equal(0, bridge.PendingEntries);

        RemoteProgressConsumer second = Consumer("00000000-0000-0000-0000-000000000042", "00000000-0000-0000-0000-000000000043");
        Assert.True(bridge.TryCreateAttempt(second, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? blocked));
        Assert.Equal(1, bridge.PendingEntries);

        RemoteProgressConsumer refreshed = active with { ConsumerEpoch = 4, ConsumerClaimId = "00000000-0000-0000-0000-000000000041", GatewayInstanceId = "gateway-b", RoutingOwnerFencingToken = 8 };
        Assert.False(bridge.TryCreateAttempt(refreshed, Zone, 9, "forest", false, out _));

        Assert.True(bridge.TryBegin(blocked!, default));
        await transport.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, bridge.OutstandingOperations);
        Assert.Equal(1, bridge.PendingEntries);
        Assert.Equal(2, transport.PrepareCalls);

        transport.RefreshRelease.SetResult(Response("Ok", blocked!.PlacementId));
        RemoteZonePlacementCompletion prepared = await WaitAsync(bridge);
        Assert.Equal(1, bridge.OutstandingOperations);
        bridge.ReleaseCompletion(prepared);
        Assert.Equal(0, bridge.OutstandingOperations);
        Assert.Equal(1, bridge.PendingEntries);

        Assert.True(bridge.TryCreateAttempt(second, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? secondActivate));
        Assert.True(bridge.TryBegin(secondActivate!, default));
        RemoteZonePlacementCompletion secondActivated = await WaitAsync(bridge);
        Assert.Equal(0, bridge.PendingEntries);
        bridge.ReleaseCompletion(secondActivated);
        Assert.True(bridge.TryMarkZoneReady(secondActivate!));

        Assert.True(bridge.TryCreateAttempt(refreshed, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? firstRefresh));
        Assert.Equal(1, bridge.PendingEntries);
        Assert.True(bridge.TryBegin(firstRefresh!, default));
        bridge.ReleaseCompletion(await WaitAsync(bridge));
        Assert.Equal(3, transport.PrepareCalls);
    }

    [Fact]
    public async Task ExceptionalAndDisposedQueuedCompletionsRecoverPermitsExactlyOnce()
    {
        var failing = new ThrowingTransport();
        using var bridge = new RemoteZonePlacementAdmissionBridge(failing, 1);
        Assert.True(bridge.TryCreateAttempt(Consumer(), Zone, 9, "forest", false, out RemoteZonePlacementAttempt? attempt));
        Assert.True(bridge.TryBegin(attempt!, default));
        RemoteZonePlacementCompletion failed = await WaitAsync(bridge);
        Assert.Equal("Unavailable", failed.Outcome);
        Assert.Equal(1, bridge.OutstandingOperations);
        bridge.ReleaseCompletion(failed);
        bridge.ReleaseCompletion(failed);
        Assert.Equal(0, bridge.OutstandingOperations);

        var queuedTransport = new ScriptedTransport();
        var queuedBridge = new RemoteZonePlacementAdmissionBridge(queuedTransport, 1);
        Assert.True(queuedBridge.TryCreateAttempt(Consumer("00000000-0000-0000-0000-000000000044", "00000000-0000-0000-0000-000000000045"), Zone, 9, "forest", false, out RemoteZonePlacementAttempt? queuedAttempt));
        Assert.True(queuedBridge.TryBegin(queuedAttempt!, default));
        RemoteZonePlacementCompletion queued = await WaitAsync(queuedBridge);
        Assert.Equal(1, queuedBridge.OutstandingOperations);
        queuedBridge.Dispose();
        Assert.Equal(0, queuedBridge.OutstandingOperations);
        queuedBridge.ReleaseCompletion(queued);
        Assert.Equal(0, queuedBridge.OutstandingOperations);
    }

    [Fact]
    public async Task CallbackPermitBoundAndSequentialActiveEntriesDoNotExhaustTheWorkerPool()
    {
        var blocking = new BlockingTransport();
        using var bridge = new RemoteZonePlacementAdmissionBridge(blocking, 1);
        Assert.True(bridge.TryCreateAttempt(Consumer(), Zone, 9, "forest", false, out RemoteZonePlacementAttempt? first));
        Assert.True(bridge.TryBegin(first!, default));
        await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, bridge.OutstandingOperations);
        Assert.False(bridge.TryCreateAttempt(Consumer("00000000-0000-0000-0000-000000000021"), Zone, 9, "forest", false, out _));
        blocking.Release.SetResult(Response("Ok", first!.PlacementId));
        RemoteZonePlacementCompletion completion = await WaitAsync(bridge);
        Assert.Equal(1, bridge.OutstandingOperations);
        bridge.ReleaseCompletion(completion);
        Assert.Equal(0, bridge.OutstandingOperations);

        var sequential = new ScriptedTransport();
        using var many = new RemoteZonePlacementAdmissionBridge(sequential, 1);
        for (int i = 0; i < 33; i++)
        {
            string auth = $"00000000-0000-0000-0000-{i + 100:000000000000}";
            RemoteProgressConsumer consumer = Consumer(auth, $"00000000-0000-0000-0000-{i + 200:000000000000}");
            await StartAndRelease(many, consumer);
            (RemoteZonePlacementAttempt activation, RemoteZonePlacementCompletion activationCompletion) = await Start(many, consumer);
            Assert.True(activationCompletion.IsReady);
            many.ReleaseCompletion(activationCompletion);
            Assert.True(many.TryMarkZoneReady(activation));
            Assert.Equal(0, many.PendingEntries);
            Assert.Equal(0, many.OutstandingOperations);
        }
    }

    [Fact]
    public async Task DisposeDropsLateCompletionAndCannotCreateAReplacementEntry()
    {
        var transport = new BlockingTransport();
        var bridge = new RemoteZonePlacementAdmissionBridge(transport);
        Assert.True(bridge.TryCreateAttempt(Consumer(), Zone, 9, "forest", false, out RemoteZonePlacementAttempt? attempt));
        Assert.True(bridge.TryBegin(attempt!, default));
        await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bridge.Dispose();
        transport.Release.SetResult(Response("Ok", attempt!.PlacementId));
        for (int i = 0; i < 100 && bridge.OutstandingOperations != 0; i++) await Task.Delay(5);
        Assert.Equal(0, bridge.OutstandingOperations); Assert.Equal(0, bridge.QueuedCompletions);
        Assert.False(bridge.TryCreateAttempt(Consumer(), Zone, 9, "forest", false, out _));
    }

    [Fact]
    public async Task LoopbackNormalClientPreservesRetryCancelAndCloseBodiesAndOrder()
    {
        using var listener = new HttpListener();
        int port; using (var socket = new TcpListener(IPAddress.Loopback, 0)) { socket.Start(); port = ((IPEndPoint)socket.LocalEndpoint).Port; }
        listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        var observed = new ConcurrentQueue<(string Path, JsonElement Body)>();
        string[] outcomes = ["Ok", "InvalidPlacement", "Ok", "Ok", "Busy", "Ok", "Ok"];
        Task server = Task.Run(async () =>
        {
            for (int i = 0; i < outcomes.Length; i++)
            {
                HttpListenerContext context = await listener.GetContextAsync();
                JsonDocument body = await JsonDocument.ParseAsync(context.Request.InputStream);
                string placement = context.Request.Url!.AbsolutePath.EndsWith("/close", StringComparison.Ordinal) ? body.RootElement.GetProperty("Placement").GetProperty("PlacementId").GetString()! : body.RootElement.GetProperty("PlacementId").GetString()!;
                observed.Enqueue((context.Request.Url.AbsolutePath, body.RootElement.Clone()));
                byte[] response = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Response(outcomes[i], placement)));
                context.Response.StatusCode = 200; context.Response.ContentType = "application/json"; context.Response.ContentLength64 = response.Length;
                await context.Response.OutputStream.WriteAsync(response); context.Response.Close(); body.Dispose();
            }
        });
        using var client = new NormalProgressClient(new Uri($"http://127.0.0.1:{port}/"), "test-secret");
        using var bridge = new RemoteZonePlacementAdmissionBridge(new NormalZonePlacementTransport(client));
        RemoteProgressConsumer first = Consumer();
        await StartAndRelease(bridge, first); await StartAndRelease(bridge, first); await StartAndRelease(bridge, first);
        RemoteProgressConsumer second = Consumer("00000000-0000-0000-0000-000000000031", "00000000-0000-0000-0000-000000000032");
        await StartAndRelease(bridge, second);
        RemoteZonePlacementAttempt busy = await StartAndRelease(bridge, second);
        (RemoteZonePlacementAttempt activated, RemoteZonePlacementCompletion activation) = await Start(bridge, second);
        bridge.ReleaseCompletion(activation); Assert.True(bridge.TryMarkZoneReady(activated));
        Assert.True(bridge.TryBeginCleanedZeroEventsClose(second, Zone, 9, "forest", new(true, true, true, false, false, false), out RemoteZonePlacementAttempt? close));
        Assert.True(bridge.TryBegin(close!, default)); bridge.ReleaseCompletion(await WaitAsync(bridge));
        await server.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["/api/progress/placements/prepare", "/api/progress/placements/activate", "/api/progress/placements/prepared/cancel", "/api/progress/placements/prepare", "/api/progress/placements/activate", "/api/progress/placements/activate", "/api/progress/placements/close"], observed.Select(x => x.Path));
        Assert.All(observed, item => Assert.Equal(Zone, item.Body.TryGetProperty("Placement", out JsonElement placement) ? placement.GetProperty("ZoneId").GetString() : item.Body.GetProperty("ZoneId").GetString()));
        Assert.Equal(0, observed.Last().Body.GetProperty("FinalSequence").GetInt64());
    }

    private static RemoteProgressConsumer Consumer(string auth = Auth, string claim = Claim) => new("alice", auth, 2, 3, claim, "gateway-a", 7);
    private static ZoneAdmissionCommitted2Packet Commit(RemoteProgressConsumer consumer, string placementId,
        string zoneId, string zoneName, long zoneGeneration, string admissionAttemptId, string purpose, string transferId) => new()
    {
        ProtocolVersion = 2,
        SessionId = "session-alice",
        UserId = consumer.UserId,
        AuthSessionId = consumer.AuthSessionId,
        SessionEpoch = consumer.SessionEpoch,
        ConsumerEpoch = consumer.ConsumerEpoch,
        ConsumerClaimId = consumer.ConsumerClaimId,
        GatewayInstanceId = consumer.GatewayInstanceId,
        RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken,
        PlacementId = placementId,
        ZoneId = zoneId,
        ZoneName = zoneName,
        ZoneGeneration = zoneGeneration,
        AdmissionAttemptId = admissionAttemptId,
        AdmissionPurpose = purpose,
        TransferId = transferId,
    };
    private static ZonePlacementResponse Response(string outcome, string placement) => new() { Outcome = outcome, PlacementId = placement };
    private static Task<ZonePlacementResponse> Result(string outcome, string placement) => outcome == "Canceled"
        ? Task.FromCanceled<ZonePlacementResponse>(new CancellationToken(true)) : Task.FromResult(Response(outcome, placement));
    private static void AssertConsumer(ZonePlacementRequest request, RemoteProgressConsumer consumer)
    { Assert.Equal(consumer.UserId, request.UserId); Assert.Equal(consumer.SessionEpoch, request.SessionEpoch); Assert.Equal(consumer.AuthSessionId, request.AuthSessionId); Assert.Equal(consumer.ConsumerEpoch, request.ConsumerEpoch); Assert.Equal(consumer.ConsumerClaimId, request.ConsumerClaimId); Assert.Equal(consumer.GatewayInstanceId, request.GatewayInstanceId); Assert.Equal(consumer.RoutingOwnerFencingToken, request.RoutingOwnerFencingToken); }
    private static void AssertConsumer(PreparedPlacementCancelRequest request, RemoteProgressConsumer consumer)
    { Assert.Equal(consumer.UserId, request.UserId); Assert.Equal(consumer.SessionEpoch, request.SessionEpoch); Assert.Equal(consumer.AuthSessionId, request.AuthSessionId); Assert.Equal(consumer.ConsumerEpoch, request.ConsumerEpoch); Assert.Equal(consumer.ConsumerClaimId, request.ConsumerClaimId); Assert.Equal(consumer.GatewayInstanceId, request.GatewayInstanceId); Assert.Equal(consumer.RoutingOwnerFencingToken, request.RoutingOwnerFencingToken); }
    private static void RemoteZonePlacementConsumerAssertions(RemoteZonePlacementAttempt attempt, RemoteProgressConsumer consumer) => Assert.Equal(consumer, attempt.Consumer);
    private static async Task<RemoteZonePlacementAttempt> StartAndRelease(RemoteZonePlacementAdmissionBridge bridge, RemoteProgressConsumer consumer)
    { (RemoteZonePlacementAttempt attempt, RemoteZonePlacementCompletion completion) = await Start(bridge, consumer); bridge.ReleaseCompletion(completion); return attempt; }
    private static async Task<RemoteZonePlacementAttempt> ActivateInitial(RemoteZonePlacementAdmissionBridge bridge, RemoteProgressConsumer consumer)
    {
        RemoteZonePlacementAttempt prepare = await StartAndRelease(bridge, consumer);
        (RemoteZonePlacementAttempt activate, RemoteZonePlacementCompletion completion) = await Start(bridge, consumer);
        Assert.True(completion.IsReady);
        bridge.ReleaseCompletion(completion);
        Assert.True(bridge.TryMarkZoneReady(activate));
        return prepare;
    }
    private static async Task<(RemoteZonePlacementAttempt Attempt, RemoteZonePlacementCompletion Completion)> Start(RemoteZonePlacementAdmissionBridge bridge, RemoteProgressConsumer consumer)
    {
        Assert.True(bridge.TryCreateAttempt(consumer, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? attempt));
        Assert.True(bridge.TryBegin(attempt!, default)); RemoteZonePlacementCompletion completion = await WaitAsync(bridge); return (attempt!, completion);
    }
    private static async Task<RemoteZonePlacementCompletion> WaitAsync(RemoteZonePlacementAdmissionBridge bridge)
    { for (int i = 0; i < 200; i++) { if (bridge.TryDequeue(out RemoteZonePlacementCompletion? completion)) return completion!; await Task.Delay(5); } throw new TimeoutException("placement completion was not queued"); }

    private sealed class ScriptedTransport : IRemoteZonePlacementTransport
    {
        internal ConcurrentQueue<string> PrepareOutcomes { get; } = new(); internal ConcurrentQueue<string> ActivateOutcomes { get; } = new(); internal ConcurrentQueue<string> CancelOutcomes { get; } = new(); internal ConcurrentQueue<string> CloseOutcomes { get; } = new();
        internal List<string> Operations { get; } = []; internal List<ZonePlacementRequest> Requests { get; } = []; internal List<PreparedPlacementCancelRequest> Cancels { get; } = []; internal List<ZonePlacementCloseRequest> Closes { get; } = [];
        public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest request, CancellationToken _) { Operations.Add("Prepare"); Requests.Add(request); return Result(PrepareOutcomes.TryDequeue(out string? o) ? o : "Ok", request.PlacementId); }
        public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest request, CancellationToken _) { Operations.Add("Activate"); Requests.Add(request); return Result(ActivateOutcomes.TryDequeue(out string? o) ? o : "Ok", request.PlacementId); }
        public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest request, CancellationToken _) { Operations.Add("Cancel"); Cancels.Add(request); return Task.FromResult(Response(CancelOutcomes.TryDequeue(out string? o) ? o : "Ok", request.PlacementId)); }
        public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest request, CancellationToken _) { Operations.Add("Close"); Closes.Add(request); return Result(CloseOutcomes.TryDequeue(out string? o) ? o : "Ok", request.Placement.PlacementId); }
    }
    private sealed class BlockingTransport : IRemoteZonePlacementTransport
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); internal TaskCompletionSource<ZonePlacementResponse> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest _, CancellationToken __) { Started.TrySetResult(); return Release.Task; }
        public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.PlacementId));
        public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.PlacementId));
        public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.Placement.PlacementId));
    }
    private sealed class CloseBlockingTransport : IRemoteZonePlacementTransport
    {
        internal TaskCompletionSource CloseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ZonePlacementResponse> CloseRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.PlacementId));
        public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.PlacementId));
        public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.PlacementId));
        public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest request, CancellationToken _)
        { CloseStarted.TrySetResult(); return CloseRelease.Task; }
    }

    private sealed class RefreshBlockingTransport : IRemoteZonePlacementTransport
    {
        private int _prepareCalls;
        internal int PrepareCalls => Volatile.Read(ref _prepareCalls);
        internal TaskCompletionSource RefreshStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ZonePlacementResponse> RefreshRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest request, CancellationToken _)
        {
            if (Interlocked.Increment(ref _prepareCalls) == 2)
            {
                RefreshStarted.TrySetResult();
                return RefreshRelease.Task;
            }
            return Task.FromResult(Response("Ok", request.PlacementId));
        }
        public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.PlacementId));
        public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.PlacementId));
        public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest request, CancellationToken _) => Task.FromResult(Response("Ok", request.Placement.PlacementId));
    }

    private sealed class ThrowingTransport : IRemoteZonePlacementTransport
    {
        public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest _, CancellationToken __) => Task.FromException<ZonePlacementResponse>(new InvalidOperationException("simulated transport failure"));
        public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest _, CancellationToken __) => Task.FromException<ZonePlacementResponse>(new InvalidOperationException("simulated transport failure"));
        public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest _, CancellationToken __) => Task.FromException<ZonePlacementResponse>(new InvalidOperationException("simulated transport failure"));
        public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest _, CancellationToken __) => Task.FromException<ZonePlacementResponse>(new InvalidOperationException("simulated transport failure"));
    }
}
