using LiteNetLib;
using Seamless.Progression;
using Seamless.ZoneTransfer;
using System.Diagnostics;

namespace GatewayServer;

internal partial class GateWayServer
{
    private enum RemoteTransferHostPhase
    {
        PrepareInFlight,
        PrepareRetry,
        CancelInFlight,
        CancelRetry,
        PreparedCancelPending,
        Prepared,
        HandoffSent,
        DrainBegun,
        SwitchInFlight,
        SwitchRetry,
        CommitSent,
        Activated,
        RetireSent,
        ConfirmingRetirement,
        RecoveryRequired,
    }

    private enum RemoteTransferRecoveryReason
    {
        None,
        HandoffBindRejected,
        DestinationReservationRejected,
        SwitchCompletionRejected,
        DestinationAdmissionFailedAfterDrain,
        DestinationActivationRejected,
        PlacementAdoptionRejected,
        OwnershipRenewalFailed,
        OwnerLostBeforeCancellation,
        OwnerLostAfterDrain,
        PlacementCancellationRejected,
        RetirementCompletionRejected,
    }

    private sealed class PendingRemoteTransfer
    {
        internal required GatewaySession Session;
        internal required ZoneConnection SourceZone;
        internal required ZoneConnection DestinationZone;
        internal required RemoteProgressConsumer Consumer;
        internal required ZoneTransferAdmissionTuple Source;
        internal required ZoneTransferAdmissionTuple Destination;
        internal required PendingJoin JoinRequest;
        internal required string TransferId;
        internal required string HandoffId;
        internal required ClientJoin2Packet DestinationJoin;
        internal RemoteTransferHostPhase Phase;
        internal bool DestinationJoinQueued;
        internal bool DestinationReadyReceived;
        internal ZoneTransferSkillHandoffPayload? HandoffPayload;
        internal ZoneTransferSkillHandoff2Packet? HandoffPacket;
        internal object? RetryPacket;
        internal DateTime NextSendUtc = DateTime.MinValue;
        internal int RetryExponent;
        internal string RetirementId = Guid.NewGuid().ToString("D");
        internal bool AbortRequested;
        internal bool DestinationRoutingActivated;
        internal bool SourceAdmissionRetired;
        internal bool PreparedCancelQueued;
        internal DeferredRemoteTransferIntent? DeferredNextIntent;
        internal RemoteTransferRecoveryReason RecoveryReason;
        internal string ObservedDiagnosticPhase = string.Empty;
        internal DateTime DiagnosticPhaseSinceUtc = DateTime.MinValue;
        internal bool DiagnosticWarningEmitted;
        internal bool HasMotionState;
        internal float LatestSpawnX;
        internal float LatestSpawnY;
        internal float LatestSpawnZ;
        internal float LatestVelocityX;
        internal float LatestVelocityY;
        internal float LatestVelocityZ;
        internal bool HasInputState;
        internal float LatestInputX;
        internal float LatestInputY;
        internal bool LatestIsSprinting;
        internal int SourceEntityId = -1;
        internal long DrainReadyReceivedTicks;
    }

    private sealed class DeferredRemoteTransferIntent
    {
        internal required GatewaySession Session;
        internal required ZoneConnection SourceZone;
        internal required RemoteProgressConsumer Consumer;
        internal required ZoneTransferAdmissionTuple Source;
        internal required ZoneTransferRequestPacket Request;
    }

    private static GatewayTransferPlacementCoordinator? _transferPlacements;
    private static GatewayTransferSkillHandoffCoordinator? _transferSkillHandoffs;
    private static byte[]? _transferOrchestrationKey;
    private static readonly Dictionary<string, PendingRemoteTransfer> PendingRemoteTransfersBySession = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, PendingRemoteTransfer> PendingRemoteTransfersById = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, PendingRemoteTransfer> PendingRemoteTransfersByRetirementId = new(StringComparer.Ordinal);
    private static readonly LinkedList<PendingRemoteTransfer> PendingRemoteTransferRetryOrder = new();
    private static readonly TimeSpan RemoteTransferRetryBaseDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RemoteTransferRetryMaximumDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RemoteTransferStallWarningDelay = TimeSpan.FromSeconds(10);
    private const int MaximumRemoteTransferRetryExponent = 5;

    private static void InitializeTransferOrchestration(int maximumPerZone, int maximumZones)
    {
        if (_remoteProgressRuntime is null || _security is null ||
            !ZoneTransferHandoffSecret.TryDecode(_security.ZoneTransferHandoffSecret, out byte[] key))
            throw new InvalidOperationException("Remote transfer orchestration requires its dedicated credential.");
        _transferPlacements = _remoteProgressRuntime.TransferPlacements;
        _transferOrchestrationKey = (byte[])key.Clone();
        _transferSkillHandoffs = new GatewayTransferSkillHandoffCoordinator(
            SkillExecutions, Skills, CurrentSkillCatalog, key, checked(maximumPerZone * maximumZones));
    }

    private static void ResetTransferOrchestration()
    {
        PendingRemoteTransfersBySession.Clear();
        PendingRemoteTransfersById.Clear();
        PendingRemoteTransfersByRetirementId.Clear();
        PendingRemoteTransferRetryOrder.Clear();
        _transferPlacements = null;
        _transferSkillHandoffs = null;
        if(_transferOrchestrationKey is not null)Array.Clear(_transferOrchestrationKey,0,_transferOrchestrationKey.Length);
        _transferOrchestrationKey = null;
    }

    private static bool TryBeginRemoteTransfer(PendingJoin pending, ZoneConnection destinationZone)
    {
        GatewaySession session = pending.Session;
        if (_security?.ProgressMode != GatewayProgressMode.Remote) return false;
        if (pending.IsRecovery || pending.IsPrewarm) return false;
        if (_transferPlacements is null || _transferSkillHandoffs is null || _zoneEventRuntime is null) return false;
        if (session.RemoteProgressConsumer is not RemoteProgressConsumer consumer) return false;
        if (session.ZonePeer is not NetPeer sourcePeer || !ZonesByPeer.TryGetValue(sourcePeer, out ZoneConnection? sourceZone)) return false;
        if (!IsCurrentZoneRegistration(sourceZone) || !IsCurrentZoneRegistration(destinationZone)) return false;
        if (ReferenceEquals(sourceZone, destinationZone)) return false;
        if (!_zoneEventRuntime.TryGetCurrentActiveAdmissionSnapshot(session, ZoneEventAuthority(sourceZone), out GatewayZoneEventRuntime.ActiveAdmissionSnapshot active))
            return false;

        if (PendingRemoteTransfersBySession.TryGetValue(session.SessionId, out PendingRemoteTransfer? existing))
            return existing.DestinationZone == destinationZone;

        if (!TryResolveJoinCombatStats(session, out int currentHealth, out int maxHealth, out int attack))
            return false;
        // Remote admission も legacy ClientJoin と同じく、送信直前に source local を destination frame へ
        // 一度だけ射影する。prepare/retry はこの immutable body を再送するだけで再変換しない。
        if (!TryTranslateJoin(pending, destinationZone, out float spawnX, out float spawnY, out float spawnZ))
            return false;

        string transferId = Guid.NewGuid().ToString("D");
        ZoneTransferAdmissionTuple source = Tuple(active);
        ZoneTransferAdmissionTuple destination = new(
            2, session.SessionId, consumer.UserId, consumer.AuthSessionId, consumer.SessionEpoch, consumer.ConsumerEpoch,
            consumer.ConsumerClaimId, consumer.GatewayInstanceId, consumer.RoutingOwnerFencingToken,
            Guid.NewGuid().ToString("D"), destinationZone.ZoneManagerId, destinationZone.ZoneName, destinationZone.ZoneGeneration,
            Guid.NewGuid().ToString("D"), "Transfer", transferId);
        bool handoffReserved = _transferSkillHandoffs.TryReserve(source, destination, transferId, out string handoffId, out _);
        bool preparationStarted = handoffReserved &&
            _transferPlacements.TryBeginPreparation(source, destination, transferId, handoffId, consumer, CancellationToken.None);
        if (!preparationStarted)
        {
            if (handoffReserved)
                _transferSkillHandoffs.TryAbort(transferId, source);
            return false;
        }

        var destinationJoin = new ClientJoin2Packet
        {
            SessionId=session.SessionId,UserId=session.UserId,AuthSessionId=consumer.AuthSessionId,SessionEpoch=consumer.SessionEpoch,
            ConsumerEpoch=consumer.ConsumerEpoch,ConsumerClaimId=consumer.ConsumerClaimId,GatewayInstanceId=consumer.GatewayInstanceId,
            RoutingOwnerFencingToken=consumer.RoutingOwnerFencingToken,PlacementId=destination.PlacementId,ZoneId=destination.ZoneId,
            ZoneName=destination.ZoneName,ZoneGeneration=destination.ZoneGeneration,AdmissionAttemptId=destination.AdmissionAttemptId,
            AdmissionPurpose="Transfer",TransferId=transferId,SpawnX=spawnX,SpawnY=spawnY,SpawnZ=spawnZ,
            VelocityX=pending.VelocityX,VelocityY=pending.VelocityY,VelocityZ=pending.VelocityZ,
            CurrentHealth=currentHealth,MaxHealth=maxHealth,Attack=attack,FlatDefense=ResolveRemoteFlatDefense(session),
        };
        var transfer = new PendingRemoteTransfer
        {
            Session=session,SourceZone=sourceZone,DestinationZone=destinationZone,Consumer=consumer,Source=source.Copy(),Destination=destination.Copy(),
            JoinRequest=pending,TransferId=transferId,HandoffId=handoffId,DestinationJoin=destinationJoin,Phase=RemoteTransferHostPhase.PrepareInFlight,
        };
        PendingRemoteTransfersBySession.Add(session.SessionId, transfer);
        PendingRemoteTransfersById.Add(transferId, transfer);
        PendingRemoteTransfersByRetirementId.Add(transfer.RetirementId, transfer);
        PendingRemoteTransferRetryOrder.AddLast(transfer);
        session.IsTransferPending=true;session.PendingTransferZonePeer=destinationZone.Peer;session.PendingTransferZoneId=destinationZone.ZoneId;
        session.PendingTransferZoneName=destinationZone.ZoneName;session.PendingTransferStartedUtc=DateTime.UtcNow;
        return true;
    }

    private static void PumpRemoteTransfers()
    {
        DrainTransferPlacementCompletions();
        DateTime diagnosticNowUtc = DateTime.UtcNow;
        foreach (PendingRemoteTransfer transfer in PendingRemoteTransfersById.Values.ToArray())
        {
            if (TryBuildRemoteTransferStallWarning(
                transfer.SourceZone.ZoneId, transfer.DestinationZone.ZoneId, transfer.Phase.ToString(),
                transfer.DestinationReadyReceived, transfer.RecoveryReason.ToString(), diagnosticNowUtc, ref transfer.ObservedDiagnosticPhase,
                ref transfer.DiagnosticPhaseSinceUtc, ref transfer.DiagnosticWarningEmitted, out string warning))
                Console.WriteLine(warning);
            if (!IsRemoteTransferOwnerCurrent(transfer))
            {
                MarkRemoteTransferOwnerLost(transfer);
                continue;
            }
            if (transfer.Phase == RemoteTransferHostPhase.Prepared)
            {
                if (!transfer.DestinationJoinQueued && TrySendTransferControl(transfer.DestinationZone, transfer.DestinationJoin))
                    transfer.DestinationJoinQueued=true;
                if (transfer.HandoffPayload is null && _transferSkillHandoffs?.TryDrainAndFreeze(transfer.Source,transfer.Destination,transfer.TransferId,DateTime.UtcNow,out ZoneTransferSkillHandoffPayload? payload,out string mac,out _) == true && payload is not null)
                {
                    if (_transferPlacements?.TryBindHandoff(payload) != true) { EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.HandoffBindRejected);continue; }
                    transfer.HandoffPayload=payload.Copy();
                    transfer.HandoffPacket=new ZoneTransferSkillHandoff2Packet{PayloadHash=payload.PayloadHash(),PayloadBase64=payload.EncodeBase64(),Mac=mac};
                    if (transfer.DestinationReadyReceived) _transferPlacements.TryMarkDestinationReady(transfer.TransferId,transfer.Destination);
                    SetRemoteTransferRetry(transfer,transfer.HandoffPacket);
                    transfer.Phase=RemoteTransferHostPhase.HandoffSent;
                }
            }
            if (transfer.Phase == RemoteTransferHostPhase.HandoffSent && transfer.DestinationReadyReceived &&
                transfer.HandoffPacket is ZoneTransferSkillHandoff2Packet handoff &&
                _transferPlacements?.TryCreateDrainBegin(transfer.TransferId,transfer.RetirementId,
                    handoff.PayloadBase64,handoff.Mac,out ZoneTransferDrainBegin2Packet begin)==true)
            { SetRemoteTransferRetry(transfer,begin);transfer.Phase=RemoteTransferHostPhase.DrainBegun; }
            if (transfer.Phase == RemoteTransferHostPhase.Activated) TryQueueSourceRetirement(transfer);
        }
        FlushRemoteTransferRetries();
    }

    internal static bool TryBuildRemoteTransferStallWarning(
        int sourceZone, int destinationZone, string phase, bool destinationReadyReceived, string recoveryReason, DateTime nowUtc,
        ref string observedPhase, ref DateTime phaseSinceUtc, ref bool warningEmitted, out string warning)
    {
        warning = string.Empty;
        if (!string.Equals(observedPhase, phase, StringComparison.Ordinal) ||
            phaseSinceUtc == DateTime.MinValue || nowUtc < phaseSinceUtc)
        {
            observedPhase = phase;
            phaseSinceUtc = nowUtc;
            warningEmitted = false;
            return false;
        }
        if (warningEmitted || nowUtc - phaseSinceUtc < RemoteTransferStallWarningDelay)
            return false;

        warningEmitted = true;
        string reason = string.Equals(phase, RemoteTransferHostPhase.RecoveryRequired.ToString(), StringComparison.Ordinal)
            ? $", reason={recoveryReason}"
            : string.Empty;
        warning = $"[WARN] Remote transfer stalled: sourceZone={sourceZone}, destinationZone={destinationZone}, phase={phase}, destinationReady={destinationReadyReceived}{reason}.";
        return true;
    }

    private static bool TryDeferRemoteTransferIntent(GatewaySession session,NetPeer peer,ZoneTransferRequestPacket packet)
    {
        if(session is null||peer is null||packet is null||packet.IsPrewarm||
            !PendingRemoteTransfersBySession.TryGetValue(session.SessionId,out PendingRemoteTransfer? transfer)||
            !ReferenceEquals(transfer.Session,session)||!transfer.DestinationRoutingActivated||
            transfer.Phase is not (RemoteTransferHostPhase.Activated or RemoteTransferHostPhase.RetireSent or RemoteTransferHostPhase.ConfirmingRetirement)||
            !IsRemoteTransferSessionOwnerCurrent(transfer)||session.ZonePeer!=peer||transfer.DestinationZone.Peer!=peer||
            !IsCurrentZoneRegistration(transfer.DestinationZone)||session.RemoteProgressConsumer!=transfer.Consumer||
            _zoneEventRuntime?.TryGetCurrentActiveAdmissionSnapshot(session,ZoneEventAuthority(transfer.DestinationZone),out GatewayZoneEventRuntime.ActiveAdmissionSnapshot active)!=true||
            !Tuple(active).Equals(transfer.Destination))return false;
        transfer.DeferredNextIntent??=new DeferredRemoteTransferIntent
        {
            Session=session,SourceZone=transfer.DestinationZone,Consumer=transfer.Consumer,Source=transfer.Destination.Copy(),
            Request=CopyTransferRequest(packet),
        };
        return true;
    }

    private static void DispatchDeferredRemoteTransferIntent(DeferredRemoteTransferIntent? deferred)
    {
        if(deferred is null||!IsCurrentSessionReference(deferred.Session)||deferred.Session.IsTransferPending||
            deferred.Session.ZonePeer!=deferred.SourceZone.Peer||!IsCurrentZoneRegistration(deferred.SourceZone)||
            deferred.Session.RemoteProgressConsumer!=deferred.Consumer||
            deferred.Session.OwnershipFencingToken!=deferred.Consumer.RoutingOwnerFencingToken||
            _zoneEventRuntime?.TryGetCurrentActiveAdmissionSnapshot(deferred.Session,ZoneEventAuthority(deferred.SourceZone),out GatewayZoneEventRuntime.ActiveAdmissionSnapshot active)!=true||
            !Tuple(active).Equals(deferred.Source))return;
        OnZoneTransferRequest(deferred.Request,deferred.SourceZone.Peer);
    }

    private static void DrainTransferPlacementCompletions()
    {
        while (_transferPlacements?.TryDequeue(out GatewayTransferPlacementCompletion? completion)==true)
        {
            if (!PendingRemoteTransfersById.TryGetValue(completion.TransferId,out PendingRemoteTransfer? transfer)) continue;
            if(!IsRemoteTransferOwnerCurrent(transfer)&&completion.Operation!="Cancel")
            {
                if(completion.Operation=="Prepare")
                    transfer.Phase=completion.Outcome=="Ok"?RemoteTransferHostPhase.Prepared:RemoteTransferHostPhase.PrepareRetry;
                MarkRemoteTransferOwnerLost(transfer);
                continue;
            }
            if (completion.Operation=="Prepare")
            {
                if (completion.Outcome=="Ok")
                {
                    transfer.Phase=RemoteTransferHostPhase.Prepared;
                    if(transfer.AbortRequested)AbortRemoteTransferBeforeDrain(transfer);
                }
                else if(_transferPlacements.TryGetPhase(transfer.TransferId,out GatewayTransferPlacementPhase phase)&&phase==GatewayTransferPlacementPhase.PrepareRetry)
                {transfer.Phase=RemoteTransferHostPhase.PrepareRetry;SchedulePlacementRetry(transfer);}
                else CompleteRemoteTransferAbort(transfer);
            }
            else if(completion.Operation=="Switch")
            {
                if(completion.Outcome=="Ok"&&_transferPlacements.TryCreateCommit(transfer.TransferId,out ZoneTransferCommit2Packet commit))
                {
                    PopulateRemoteTransferCommitMotion(transfer,commit);
                    ZoneAdmissionCommitted2Packet destinationCommit=Commit(transfer.Destination);
                    if(_zoneEventRuntime?.TryReserveAccepted(destinationCommit,ZoneEventAuthority(transfer.DestinationZone))!=true)
                    {EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.DestinationReservationRejected);continue;}
                    SetRemoteTransferRetry(transfer,commit);transfer.Phase=RemoteTransferHostPhase.CommitSent;
                }
                else if(_transferPlacements.TryGetPhase(transfer.TransferId,out GatewayTransferPlacementPhase phase)&&phase==GatewayTransferPlacementPhase.SwitchRetry)
                {transfer.Phase=RemoteTransferHostPhase.SwitchRetry;SchedulePlacementRetry(transfer);}
                else EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.SwitchCompletionRejected);
            }
            else if(completion.Operation=="Cancel"&&completion.Outcome=="Ok") CompleteRemoteTransferAbort(transfer);
            else if(completion.Operation=="Cancel"&&_transferPlacements.TryGetPhase(transfer.TransferId,out GatewayTransferPlacementPhase phase)&&phase==GatewayTransferPlacementPhase.CancelRetry)
            {transfer.Phase=RemoteTransferHostPhase.CancelRetry;SchedulePlacementRetry(transfer);}
        }
    }

    private static void SchedulePlacementRetry(PendingRemoteTransfer transfer)
    {
        transfer.NextSendUtc=DateTime.UtcNow.AddMilliseconds(100);
    }

    private static bool TryHandleTransferReady(ZoneInitialAdmissionResult2Packet packet,NetPeer peer)
    {
        if(packet is null||!PendingRemoteTransfersBySession.TryGetValue(packet.SessionId,out PendingRemoteTransfer? transfer))return false;
        if(!transfer.DestinationJoinQueued||transfer.DestinationZone.Peer!=peer||!IsCurrentZoneRegistration(transfer.DestinationZone)||!Matches(packet,transfer.Destination))return true;
        if(!RequireRemoteTransferOwnerCurrent(transfer))return true;
        if(packet.Outcome!="Ready")
        {
            HandleRemoteTransferAdmissionFailure(transfer);
            return true;
        }
        transfer.DestinationReadyReceived=true;
        if(transfer.HandoffPayload is not null)_transferPlacements?.TryMarkDestinationReady(transfer.TransferId,transfer.Destination);
        return true;
    }

    private static void HandleRemoteTransferAdmissionFailure(PendingRemoteTransfer transfer)
    {
        if(transfer.Phase is RemoteTransferHostPhase.PrepareInFlight or RemoteTransferHostPhase.PrepareRetry or RemoteTransferHostPhase.Prepared or RemoteTransferHostPhase.HandoffSent)
        {
            AbortRemoteTransferBeforeDrain(transfer);
            return;
        }
        if(transfer.Phase is RemoteTransferHostPhase.PreparedCancelPending or RemoteTransferHostPhase.CancelInFlight or RemoteTransferHostPhase.CancelRetry or RemoteTransferHostPhase.RecoveryRequired)return;
        _transferPlacements?.TryMarkRecoveryRequired(transfer.TransferId);
        EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.DestinationAdmissionFailedAfterDrain);
    }

    private static void OnZoneTransferSkillHandoffAck2(ZoneTransferSkillHandoffAck2Packet packet,NetPeer peer)
    {
        if(packet is null||!ZoneTransferSkillHandoffPacketValidation.IsValid(packet)||!PendingRemoteTransfersById.TryGetValue(packet.TransferId,out PendingRemoteTransfer? transfer))return;
        if(!RequireRemoteTransferOwnerCurrent(transfer)||transfer.Phase!=RemoteTransferHostPhase.HandoffSent||
            transfer.HandoffPacket is null||!ReferenceEquals(transfer.RetryPacket,transfer.HandoffPacket)||
            transfer.DestinationZone.Peer!=peer||!IsCurrentZoneRegistration(transfer.DestinationZone)||packet.HandoffId!=transfer.HandoffId||
            packet.PayloadHash!=transfer.HandoffPacket.PayloadHash||packet.PayloadBase64!=transfer.HandoffPacket.PayloadBase64||
            packet.Acknowledgement!=transfer.HandoffPacket.PayloadBase64+"."+transfer.HandoffPacket.PayloadHash||
            _transferPlacements?.TryMarkHandoffAcknowledged(transfer.TransferId,transfer.HandoffId,packet.PayloadHash)!=true)return;
        transfer.RetryPacket=null;transfer.NextSendUtc=DateTime.MinValue;transfer.RetryExponent=0;
    }

    private static void OnZoneTransferDrainReady2(ZoneTransferDrainReady2Packet packet,NetPeer peer)
    {
        if(packet is null||!PendingRemoteTransfersById.TryGetValue(packet.TransferId,out PendingRemoteTransfer? transfer))return;
        if(!RequireRemoteTransferOwnerCurrent(transfer)||
            transfer.SourceZone.Peer!=peer||!IsCurrentZoneRegistration(transfer.SourceZone)||!Matches(packet,transfer.Source)||
            _transferPlacements?.TryAcceptDrainReady(packet)!=true||
            !_transferPlacements.TryBeginSwitch(transfer.TransferId,transfer.Consumer,CancellationToken.None,out _))return;
        CaptureDrainReadyMotionState(transfer,packet);
        transfer.RetryPacket=null;transfer.Phase=RemoteTransferHostPhase.SwitchInFlight;
    }

    private static void CaptureDrainReadyMotionState(PendingRemoteTransfer transfer,ZoneTransferDrainReady2Packet packet)
    {
        if(packet.SourceEntityId>=0)
            transfer.SourceEntityId=packet.SourceEntityId;
        else if(RemoteGameplayBindings.TryGetValue(transfer.Session.SessionId,out RemoteGameplayBinding? prevBinding))
            transfer.SourceEntityId=prevBinding.EntityId;

        if(!packet.HasMotionState||
            !HasFinitePlayerTransferState(packet.SpawnX,packet.SpawnY,packet.SpawnZ,packet.VelocityX,packet.VelocityY,packet.VelocityZ)||
            !transfer.SourceZone.CoordinateFrame.TryTranslateTo(
                transfer.DestinationZone.CoordinateFrame,
                packet.SpawnX,packet.SpawnY,packet.SpawnZ,
                out float translatedX,out float translatedY,out float translatedZ)||
            !HasFinitePlayerTransferState(translatedX,translatedY,translatedZ,packet.VelocityX,packet.VelocityY,packet.VelocityZ))
            return;

        transfer.HasMotionState=true;
        transfer.LatestSpawnX=translatedX;
        transfer.LatestSpawnY=translatedY;
        transfer.LatestSpawnZ=translatedZ;
        transfer.LatestVelocityX=packet.VelocityX;
        transfer.LatestVelocityY=packet.VelocityY;
        transfer.LatestVelocityZ=packet.VelocityZ;
        transfer.DrainReadyReceivedTicks=Stopwatch.GetTimestamp();
        if(packet.HasInputState&&float.IsFinite(packet.InputX)&&float.IsFinite(packet.InputY))
        {
            transfer.HasInputState=true;
            transfer.LatestInputX=packet.InputX;
            transfer.LatestInputY=packet.InputY;
            transfer.LatestIsSprinting=packet.IsSprinting;
        }
    }

    private static void PopulateRemoteTransferCommitMotion(PendingRemoteTransfer transfer,ZoneTransferCommit2Packet commit)
    {
        commit.SourceEntityId=transfer.SourceEntityId;
        if(!transfer.HasMotionState)return;
        commit.HasMotionState=true;
        commit.SpawnX=transfer.LatestSpawnX;
        commit.SpawnY=transfer.LatestSpawnY;
        commit.SpawnZ=transfer.LatestSpawnZ;
        commit.VelocityX=transfer.LatestVelocityX;
        commit.VelocityY=transfer.LatestVelocityY;
        commit.VelocityZ=transfer.LatestVelocityZ;
        commit.HasInputState=transfer.HasInputState;
        commit.InputX=transfer.LatestInputX;
        commit.InputY=transfer.LatestInputY;
        commit.IsSprinting=transfer.LatestIsSprinting;
        if(transfer.DrainReadyReceivedTicks>0)
        {
            double elapsed=(Stopwatch.GetTimestamp()-transfer.DrainReadyReceivedTicks)/(double)Stopwatch.Frequency;
            commit.CatchUpSeconds=(float)Math.Clamp(elapsed,0d,0.5d);
        }
    }

    private static void OnZoneTransferActivated2(ZoneTransferActivated2Packet packet,NetPeer peer)
    {
        if(packet is null||!PendingRemoteTransfersById.TryGetValue(packet.TransferId,out PendingRemoteTransfer? transfer))return;
        if(!RequireRemoteTransferOwnerCurrent(transfer)||
            transfer.DestinationZone.Peer!=peer||!IsCurrentZoneRegistration(transfer.DestinationZone)||!Matches(packet,transfer.Destination)||
            _transferPlacements?.TryAcceptActivated(packet)!=true)return;
        if(!transfer.DestinationRoutingActivated)
        {
            ZoneAdmissionCommitted2Packet destinationCommit=Commit(transfer.Destination);
            if(_zoneEventRuntime?.ActivateTransferredReservation(destinationCommit,ZoneEventAuthority(transfer.DestinationZone),DateTime.UtcNow)!=true)
            {EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.DestinationActivationRejected);return;}
            if(_remotePlacementAdmissions?.TryAdoptTransferredActive(
                    transfer.Consumer,Commit(transfer.Source),destinationCommit)!=true)
            {EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.PlacementAdoptionRejected);return;}
            NetPeer old=transfer.SourceZone.Peer;GatewaySession session=transfer.Session;
            session.ZonePeer=transfer.DestinationZone.Peer;session.CurrentZoneId=transfer.DestinationZone.ZoneId;session.CurrentZoneName=transfer.DestinationZone.ZoneName;
            session.CurrentZoneManagerId=transfer.DestinationZone.ZoneManagerId;session.LastTransferUtc=DateTime.UtcNow;
            PeerManager.Link(session.ClientPeer,transfer.DestinationZone.Peer);PeerManager.Unlink(session.ClientPeer,old);
            transfer.DestinationRoutingActivated=true;
            // Remote admission uses transfer sequence zero. Release its queued owner spawn only
            // after the client acknowledges the Gateway-authenticated destination binding.
            session.CurrentTransferSequence=0;
            ClearPendingTransfer(session);
            // 転送先の binding に束縛した permit を出し直す。通常 Zone へ戻った場合は無効化を送る。
            // permit は ownership lease の ZoneId と一致する必要があるため、先に lease へ転送先 Zone を反映する。
            ForgetRemoteAdventureOperations(session);
            if (!TryRenewSessionOwnershipOnly(session))
            {
                EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.OwnershipRenewalFailed);
                StopSessionAfterOwnershipLoss(session);
                return;
            }
            // Client は新 frame binding の ACK 後だけ gameplay/permit を受理する。ここで直接 permit を
            // 出すと、別 channel の旧 snapshot より先に新状態を見せるため、ACK handler に一任する。
            SendAuthenticatedZoneBinding(session, transfer.DestinationZone);
        }
        if(transfer.Phase==RemoteTransferHostPhase.CommitSent){transfer.RetryPacket=null;transfer.Phase=RemoteTransferHostPhase.Activated;}
    }

    private static bool TryAcceptTransferVisitDurable(ZoneEventTransportCompletion completion,ZoneConnection zone)
    {
        if(_zoneEventRuntime is null||_transferPlacements is null||
            !_zoneEventRuntime.TryValidateCompletedTransferEvent(completion,ZoneEventAuthority(zone),out GatewayZoneEventRuntime.ValidatedEventCompletion? validated)||validated is null)return false;
        using(validated)
        {
            string transferId=validated.Envelope.TransferId;
            return PendingRemoteTransfersById.TryGetValue(transferId,out PendingRemoteTransfer? transfer)&&RequireRemoteTransferOwnerCurrent(transfer)&&
                _transferPlacements.TryMintVisitDurableProof(transferId,validated,out TransferVisitDurableProof proof)&&
                _transferPlacements.TryAcceptVisitDurable(proof);
        }
    }

    private static void TryQueueSourceRetirement(PendingRemoteTransfer transfer)
    {
        if(_transferPlacements?.TryGetReadyToRetire(transfer.TransferId,out ZoneTransferOrchestrationIdentity identity,out long final)!=true)return;
        var retire=new ZoneSourceRetire2Packet{SessionId=identity.Source.SessionId,UserId=identity.Source.UserId,AuthSessionId=identity.Source.AuthSessionId,SessionEpoch=identity.Source.SessionEpoch,
            ConsumerEpoch=identity.Source.ConsumerEpoch,ConsumerClaimId=identity.Source.ConsumerClaimId,GatewayInstanceId=identity.Source.GatewayInstanceId,RoutingOwnerFencingToken=identity.Source.RoutingOwnerFencingToken,
            PlacementId=identity.Source.PlacementId,ZoneId=identity.Source.ZoneId,ZoneName=identity.Source.ZoneName,ZoneGeneration=identity.Source.ZoneGeneration,AdmissionAttemptId=identity.Source.AdmissionAttemptId,
            AdmissionPurpose=identity.Source.AdmissionPurpose,TransferId=identity.Source.TransferId,RetirementId=transfer.RetirementId,RetirementReason="Switch",FinalEventSequence=final};
        SetRemoteTransferRetry(transfer,retire);transfer.Phase=RemoteTransferHostPhase.RetireSent;
    }

    private static bool TryHandleTransferSourceRetireReceipt(ZoneSourceRetireReceipt2Packet packet,NetPeer peer)
    {
        if(packet is null||!PendingRemoteTransfersByRetirementId.TryGetValue(packet.RetirementId,out PendingRemoteTransfer? transfer))return false;
        if(!ZoneSourceRetirePacketValidation.IsValid(packet))return true;
        if(!RequireRemoteTransferOwnerCurrent(transfer))return true;
        if(transfer.Phase==RemoteTransferHostPhase.ConfirmingRetirement&&transfer.SourceZone.Peer==peer&&IsCurrentZoneRegistration(transfer.SourceZone)&&
            transfer.RetryPacket is ZoneSourceRetireConfirm2Packet replay&&MatchesRetire(replay,packet))return true;
        if(transfer.Phase!=RemoteTransferHostPhase.RetireSent||transfer.SourceZone.Peer!=peer||!IsCurrentZoneRegistration(transfer.SourceZone)||
            transfer.RetryPacket is not ZoneSourceRetire2Packet request||!MatchesRetire(request,packet))return true;
        var confirm=new ZoneSourceRetireConfirm2Packet{ProtocolVersion=packet.ProtocolVersion,SessionId=packet.SessionId,UserId=packet.UserId,AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,
            ConsumerEpoch=packet.ConsumerEpoch,ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,
            PlacementId=packet.PlacementId,ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,AdmissionAttemptId=packet.AdmissionAttemptId,
            AdmissionPurpose=packet.AdmissionPurpose,TransferId=packet.TransferId,RetirementId=packet.RetirementId,RetirementReason=packet.RetirementReason,FinalEventSequence=packet.FinalEventSequence,ReceiptId=packet.ReceiptId};
        if(!transfer.SourceAdmissionRetired)
        {
            if(_zoneEventRuntime?.TryRetireActive(Commit(transfer.Source))!=true)return true;
            transfer.SourceAdmissionRetired=true;
        }
        SetRemoteTransferRetry(transfer,confirm);transfer.Phase=RemoteTransferHostPhase.ConfirmingRetirement;
        return true;
    }

    private static void FlushRemoteTransferRetries()
    {
        DateTime now=DateTime.UtcNow;bool attempted=false;
        foreach(PendingRemoteTransfer transfer in PendingRemoteTransferRetryOrder.ToArray())
        {
            if(!PendingRemoteTransfersById.TryGetValue(transfer.TransferId,out PendingRemoteTransfer? retained)||!ReferenceEquals(retained,transfer)||transfer.Phase==RemoteTransferHostPhase.RecoveryRequired)continue;
            bool cleanupAfterOwnerLoss=transfer.Phase is RemoteTransferHostPhase.PreparedCancelPending or RemoteTransferHostPhase.CancelRetry;
            if(!IsRemoteTransferOwnerCurrent(transfer)&&!cleanupAfterOwnerLoss)continue;
            if(transfer.Phase is RemoteTransferHostPhase.PrepareRetry or RemoteTransferHostPhase.SwitchRetry or RemoteTransferHostPhase.CancelRetry)
            {
                if(transfer.NextSendUtc<=now)
                {
                    attempted=true;
                    if(_transferPlacements?.TryRetry(transfer.TransferId,transfer.Consumer,CancellationToken.None)==true)
                        transfer.Phase=transfer.Phase switch{RemoteTransferHostPhase.PrepareRetry=>RemoteTransferHostPhase.PrepareInFlight,RemoteTransferHostPhase.SwitchRetry=>RemoteTransferHostPhase.SwitchInFlight,_=>RemoteTransferHostPhase.CancelInFlight};
                }
                continue;
            }
            if(transfer.NextSendUtc>now)continue;
            if(transfer.RetryPacket is null)continue;
            attempted=true;
            ZoneConnection target=transfer.RetryPacket is ZoneTransferDrainBegin2Packet or ZoneSourceRetire2Packet or ZoneSourceRetireConfirm2Packet?transfer.SourceZone:transfer.DestinationZone;
            bool accepted=TrySendTransferControl(target,transfer.RetryPacket);
            if(accepted&&transfer.Phase==RemoteTransferHostPhase.PreparedCancelPending&&transfer.RetryPacket is ZoneInitialAdmissionCancel2Packet)
            {
                transfer.PreparedCancelQueued=true;transfer.RetryPacket=null;
                BeginPlacementCancellation(transfer);
                continue;
            }
            ScheduleRemoteTransferRetry(transfer,now);
        }
        if(attempted&&PendingRemoteTransferRetryOrder.Count>1)
        {
            LinkedListNode<PendingRemoteTransfer>? first=PendingRemoteTransferRetryOrder.First;
            if(first is not null){PendingRemoteTransferRetryOrder.RemoveFirst();PendingRemoteTransferRetryOrder.AddLast(first);}
        }
    }

    private static bool TrySendTransferControl(ZoneConnection zone,object packet)
    {
        if(!IsCurrentZoneRegistration(zone))return false;
        try{if(zone.Peer.GetPacketsCountInReliableQueue(NetChannels.Control,true)>=GatewayZoneEventRuntime.MaximumReliableControlQueue)return false;}catch{return false;}
        return packet switch
        {
            ClientJoin2Packet value=>SendControl(zone.Peer,value),ZoneTransferSkillHandoff2Packet value=>SendControl(zone.Peer,value),
            ZoneInitialAdmissionCancel2Packet value=>SendControl(zone.Peer,value),
            ZoneTransferDrainBegin2Packet value=>SendControl(zone.Peer,value),ZoneTransferDrainAbort2Packet value=>SendControl(zone.Peer,value),
            ZoneTransferCommit2Packet value=>SendControl(zone.Peer,value),ZoneSourceRetire2Packet value=>SendControl(zone.Peer,value),
            ZoneSourceRetireConfirm2Packet value=>SendControl(zone.Peer,value),ZoneTransferRetirementAppliedReceipt2Packet value=>SendControl(zone.Peer,value),_=>false,
        };
    }

    private static void SetRemoteTransferRetry(PendingRemoteTransfer transfer,object packet)
    {transfer.RetryPacket=packet;transfer.NextSendUtc=DateTime.MinValue;transfer.RetryExponent=0;}
    private static void ScheduleRemoteTransferRetry(PendingRemoteTransfer transfer,DateTime now)
    {int exponent=Math.Min(transfer.RetryExponent,MaximumRemoteTransferRetryExponent);long ticks=Math.Min(RemoteTransferRetryBaseDelay.Ticks<<exponent,RemoteTransferRetryMaximumDelay.Ticks);transfer.NextSendUtc=now.AddTicks(ticks);transfer.RetryExponent=Math.Min(exponent+1,MaximumRemoteTransferRetryExponent);}

    private static bool IsRemoteTransferSessionOwnerCurrent(PendingRemoteTransfer transfer)=>
        Sessions.TryGetSession(transfer.Session.SessionId,out GatewaySession? session)&&ReferenceEquals(session,transfer.Session)&&session.RemoteProgressConsumer==transfer.Consumer&&
        transfer.Session.OwnershipFencingToken==transfer.Consumer.RoutingOwnerFencingToken;

    private static bool IsRemoteTransferOwnerCurrent(PendingRemoteTransfer transfer)=>
        IsRemoteTransferSessionOwnerCurrent(transfer)&&IsCurrentZoneRegistration(transfer.SourceZone)&&IsCurrentZoneRegistration(transfer.DestinationZone);

    private static bool RequireRemoteTransferOwnerCurrent(PendingRemoteTransfer transfer)
    {
        if(IsRemoteTransferOwnerCurrent(transfer))return true;
        MarkRemoteTransferOwnerLost(transfer);
        return false;
    }

    private static void MarkRemoteTransferOwnerLost(PendingRemoteTransfer transfer)
    {
        if(transfer.Phase is RemoteTransferHostPhase.RecoveryRequired or RemoteTransferHostPhase.CancelInFlight or RemoteTransferHostPhase.CancelRetry)return;
        if(transfer.Phase==RemoteTransferHostPhase.ConfirmingRetirement&&IsRemoteTransferSessionOwnerCurrent(transfer)&&IsCurrentZoneRegistration(transfer.DestinationZone))return;
        if(transfer.Phase==RemoteTransferHostPhase.PreparedCancelPending)
        {
            if(!IsCurrentZoneRegistration(transfer.DestinationZone)){_transferPlacements?.TryMarkRecoveryRequired(transfer.TransferId);EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.OwnerLostBeforeCancellation);}
            return;
        }
        if(transfer.Phase is RemoteTransferHostPhase.PrepareInFlight or RemoteTransferHostPhase.PrepareRetry or RemoteTransferHostPhase.Prepared or RemoteTransferHostPhase.HandoffSent)
        {
            if(IsCurrentZoneRegistration(transfer.DestinationZone))AbortRemoteTransferBeforeDrain(transfer);
            else{_transferPlacements?.TryMarkRecoveryRequired(transfer.TransferId);EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.OwnerLostBeforeCancellation);}
        }
        else{_transferPlacements?.TryMarkRecoveryRequired(transfer.TransferId);EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.OwnerLostAfterDrain);}
    }

    private static void AbortRemoteTransferBeforeDrain(PendingRemoteTransfer transfer)
    {
        transfer.AbortRequested=true;
        if(transfer.Phase==RemoteTransferHostPhase.PrepareInFlight)return;
        if(!transfer.PreparedCancelQueued)
        {
            var cancel=new ZoneInitialAdmissionCancel2Packet{Reason="TransferAborted",SessionId=transfer.Destination.SessionId,UserId=transfer.Destination.UserId,
                AuthSessionId=transfer.Destination.AuthSessionId,SessionEpoch=transfer.Destination.SessionEpoch,ConsumerEpoch=transfer.Destination.ConsumerEpoch,
                ConsumerClaimId=transfer.Destination.ConsumerClaimId,GatewayInstanceId=transfer.Destination.GatewayInstanceId,RoutingOwnerFencingToken=transfer.Destination.RoutingOwnerFencingToken,
                PlacementId=transfer.Destination.PlacementId,ZoneId=transfer.Destination.ZoneId,ZoneName=transfer.Destination.ZoneName,ZoneGeneration=transfer.Destination.ZoneGeneration,
                AdmissionAttemptId=transfer.Destination.AdmissionAttemptId,AdmissionPurpose=transfer.Destination.AdmissionPurpose,TransferId=transfer.Destination.TransferId};
            SetRemoteTransferRetry(transfer,cancel);transfer.Phase=RemoteTransferHostPhase.PreparedCancelPending;
            return;
        }
        BeginPlacementCancellation(transfer);
    }

    private static void BeginPlacementCancellation(PendingRemoteTransfer transfer)
    {
        if(_transferPlacements?.TryAbortBeforeDrain(transfer.TransferId,transfer.Consumer)==true)transfer.Phase=RemoteTransferHostPhase.CancelInFlight;
        else{_transferPlacements?.TryMarkRecoveryRequired(transfer.TransferId);EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.PlacementCancellationRejected);}
    }

    private static void CompleteRemoteTransferAbort(PendingRemoteTransfer transfer)
    {
        _transferSkillHandoffs?.TryAbort(transfer.TransferId,transfer.Source);CompleteRemoteTransfer(transfer);
    }

    private static bool FinishRemoteTransferRetirement(PendingRemoteTransfer transfer)
    {
        if(_transferPlacements?.TryGetPhase(transfer.TransferId,out GatewayTransferPlacementPhase phase)!=true||phase!=GatewayTransferPlacementPhase.ReadyToRetire||
            _transferSkillHandoffs?.CanComplete(transfer.TransferId,transfer.Source)!=true||!_transferPlacements.TryCompleteRetirement(transfer.TransferId)||
            !_transferSkillHandoffs.TryComplete(transfer.TransferId,transfer.Source))
        {EnterRemoteTransferRecovery(transfer,RemoteTransferRecoveryReason.RetirementCompletionRejected);return false;}
        GatewayMetrics.ZoneTransfersSuccess.Inc();
        if(transfer.Session.TransferStartTimeTicks>0)
        {
            GatewayMetrics.ZoneTransferDuration.Observe((Stopwatch.GetTimestamp()-transfer.Session.TransferStartTimeTicks)/(double)Stopwatch.Frequency);
            transfer.Session.TransferStartTimeTicks=0;
        }
        DeferredRemoteTransferIntent? deferred=transfer.DeferredNextIntent;
        CompleteRemoteTransfer(transfer);
        DispatchDeferredRemoteTransferIntent(deferred);
        return true;
    }

    private static void EnterRemoteTransferRecovery(PendingRemoteTransfer transfer,RemoteTransferRecoveryReason reason)
    {
        if(transfer.RecoveryReason==RemoteTransferRecoveryReason.None)
            transfer.RecoveryReason=reason;
        transfer.Phase=RemoteTransferHostPhase.RecoveryRequired;
    }

    private static void CompleteRemoteTransfer(PendingRemoteTransfer transfer)
    {
        PendingRemoteTransfersBySession.Remove(transfer.Session.SessionId);PendingRemoteTransfersById.Remove(transfer.TransferId);PendingRemoteTransfersByRetirementId.Remove(transfer.RetirementId);PendingRemoteTransferRetryOrder.Remove(transfer);
        transfer.Session.IsTransferPending=false;ClearPendingTransfer(transfer.Session);
    }

    private static void OnRemoteTransferPeerLost(NetPeer peer)
    {
        foreach(PendingRemoteTransfer transfer in PendingRemoteTransfersById.Values.Where(x=>x.SourceZone.Peer==peer||x.DestinationZone.Peer==peer).ToArray())MarkRemoteTransferOwnerLost(transfer);
    }

    private static void NotifyRemoteTransferAuthority(ZoneConnection zone)
    {
        if(zone is null||!IsCurrentZoneRegistration(zone))return;
        foreach(PendingRemoteTransfer transfer in PendingRemoteTransfersById.Values)
            if(transfer.Phase==RemoteTransferHostPhase.ConfirmingRetirement&&transfer.Source.ZoneId==zone.ZoneManagerId&&
                transfer.Source.ZoneName==zone.ZoneName&&transfer.Source.ZoneGeneration==zone.ZoneGeneration)
            {transfer.SourceZone=zone;transfer.NextSendUtc=DateTime.MinValue;transfer.RetryExponent=0;}
    }

    private static void OnZoneTransferRetirementApplied2(ZoneTransferRetirementApplied2Packet packet,NetPeer peer)
    {
        if(packet is null||_transferOrchestrationKey is null||!ZoneTransferOrchestrationCanonical.Verify(packet,_transferOrchestrationKey)||
            !ZoneTransferOrchestrationCanonical.TryReadIdentity(packet,out ZoneTransferOrchestrationIdentity identity)||
            !ZonesByPeer.TryGetValue(peer,out ZoneConnection? zone)||!IsCurrentZoneRegistration(zone)||zone.ZoneManagerId!=identity.Source.ZoneId||
            zone.ZoneName!=identity.Source.ZoneName||zone.ZoneGeneration!=identity.Source.ZoneGeneration)return;
        if(PendingRemoteTransfersById.TryGetValue(identity.TransferId,out PendingRemoteTransfer? transfer))
        {
            if(!RequireRemoteTransferOwnerCurrent(transfer))return;
            var expectedIdentity=new ZoneTransferOrchestrationIdentity(transfer.HandoffId,transfer.TransferId,transfer.HandoffPacket?.PayloadHash??string.Empty,transfer.Source,transfer.Destination);
            if(transfer.Phase!=RemoteTransferHostPhase.ConfirmingRetirement||!identity.Equals(expectedIdentity)||
                transfer.RetryPacket is not ZoneSourceRetireConfirm2Packet confirm||packet.FinalEventSequence!=confirm.FinalEventSequence||
                packet.RetirementId!=confirm.RetirementId||packet.SourceRetireReceiptId!=confirm.ReceiptId||!FinishRemoteTransferRetirement(transfer))return;
        }
        SendTransferRetirementAppliedReceipt(packet,zone);
    }

    private static void SendTransferRetirementAppliedReceipt(ZoneTransferRetirementApplied2Packet packet,ZoneConnection zone)
    {
        if(_transferOrchestrationKey is null)return;
        var receipt=new ZoneTransferRetirementAppliedReceipt2Packet{FinalEventSequence=packet.FinalEventSequence,RetirementId=packet.RetirementId,SourceRetireReceiptId=packet.SourceRetireReceiptId,AppliedId=packet.AppliedId};
        ZoneTransferOrchestrationCanonical.CopyIdentity(packet,receipt);receipt.Mac=ZoneTransferOrchestrationCanonical.Sign(receipt,_transferOrchestrationKey);
        TrySendTransferControl(zone,receipt);
    }

    private static bool HasDedicatedRemoteTransferObligation(GatewaySession session) =>
        PendingRemoteTransfersBySession.TryGetValue(session.SessionId,out PendingRemoteTransfer? transfer)&&ReferenceEquals(transfer.Session,session);

    internal static bool TryGetRemoteTransferPhaseForTests(string sessionId,out string phase)
    {
        if(PendingRemoteTransfersBySession.TryGetValue(sessionId,out PendingRemoteTransfer? transfer))
        {
            phase=transfer.Phase.ToString();
            return true;
        }
        phase=string.Empty;
        return false;
    }

    private static ZoneTransferAdmissionTuple Tuple(GatewayZoneEventRuntime.ActiveAdmissionSnapshot x)=>new(2,x.SessionId,x.UserId,x.AuthSessionId,x.SessionEpoch,x.ConsumerEpoch,x.ConsumerClaimId,x.GatewayInstanceId,x.RoutingOwnerFencingToken,x.PlacementId,x.ZoneId,x.ZoneName,x.ZoneGeneration,x.AdmissionAttemptId,x.AdmissionPurpose,x.TransferId);
    private static ZoneTransferRequestPacket CopyTransferRequest(ZoneTransferRequestPacket x)=>new(){SessionId=x.SessionId,TargetZoneName=x.TargetZoneName,IsPrewarm=x.IsPrewarm,SpawnX=x.SpawnX,SpawnY=x.SpawnY,SpawnZ=x.SpawnZ,VelocityX=x.VelocityX,VelocityY=x.VelocityY,VelocityZ=x.VelocityZ};
    private static ZoneAdmissionCommitted2Packet Commit(ZoneTransferAdmissionTuple x)=>new(){SessionId=x.SessionId,UserId=x.UserId,AuthSessionId=x.AuthSessionId,SessionEpoch=x.SessionEpoch,ConsumerEpoch=x.ConsumerEpoch,ConsumerClaimId=x.ConsumerClaimId,GatewayInstanceId=x.GatewayInstanceId,RoutingOwnerFencingToken=x.RoutingOwnerFencingToken,PlacementId=x.PlacementId,ZoneId=x.ZoneId,ZoneName=x.ZoneName,ZoneGeneration=x.ZoneGeneration,AdmissionAttemptId=x.AdmissionAttemptId,AdmissionPurpose=x.AdmissionPurpose,TransferId=x.TransferId};
    private static bool Matches(ZoneInitialAdmissionResult2Packet p,ZoneTransferAdmissionTuple x)=>p.ProtocolVersion==2&&p.SessionId==x.SessionId&&p.UserId==x.UserId&&p.AuthSessionId==x.AuthSessionId&&p.SessionEpoch==x.SessionEpoch&&p.ConsumerEpoch==x.ConsumerEpoch&&p.ConsumerClaimId==x.ConsumerClaimId&&p.GatewayInstanceId==x.GatewayInstanceId&&p.RoutingOwnerFencingToken==x.RoutingOwnerFencingToken&&p.PlacementId==x.PlacementId&&p.ZoneId==x.ZoneId&&p.ZoneName==x.ZoneName&&p.ZoneGeneration==x.ZoneGeneration&&p.AdmissionAttemptId==x.AdmissionAttemptId&&p.AdmissionPurpose==x.AdmissionPurpose&&p.TransferId==x.TransferId;
    private static bool Matches(ZoneTransferOrchestrationPacket p,ZoneTransferAdmissionTuple x)=>p!=null&&p.ProtocolVersion==2&&((p.SourceSessionId==x.SessionId&&p.SourcePlacementId==x.PlacementId&&p.SourceZoneId==x.ZoneId&&p.SourceZoneGeneration==x.ZoneGeneration)||(p.DestinationSessionId==x.SessionId&&p.DestinationPlacementId==x.PlacementId&&p.DestinationZoneId==x.ZoneId&&p.DestinationZoneGeneration==x.ZoneGeneration));
    private static bool MatchesRetire(ZoneSourceRetire2Packet a,ZoneSourceRetireReceipt2Packet b)=>a.SessionId==b.SessionId&&a.UserId==b.UserId&&a.AuthSessionId==b.AuthSessionId&&a.SessionEpoch==b.SessionEpoch&&a.ConsumerEpoch==b.ConsumerEpoch&&a.ConsumerClaimId==b.ConsumerClaimId&&a.GatewayInstanceId==b.GatewayInstanceId&&a.RoutingOwnerFencingToken==b.RoutingOwnerFencingToken&&a.PlacementId==b.PlacementId&&a.ZoneId==b.ZoneId&&a.ZoneName==b.ZoneName&&a.ZoneGeneration==b.ZoneGeneration&&a.AdmissionAttemptId==b.AdmissionAttemptId&&a.AdmissionPurpose==b.AdmissionPurpose&&a.TransferId==b.TransferId&&a.RetirementId==b.RetirementId&&a.RetirementReason==b.RetirementReason&&a.FinalEventSequence==b.FinalEventSequence;
    private static bool MatchesRetire(ZoneSourceRetireConfirm2Packet a,ZoneSourceRetireReceipt2Packet b)=>a.ProtocolVersion==b.ProtocolVersion&&a.SessionId==b.SessionId&&a.UserId==b.UserId&&a.AuthSessionId==b.AuthSessionId&&a.SessionEpoch==b.SessionEpoch&&a.ConsumerEpoch==b.ConsumerEpoch&&a.ConsumerClaimId==b.ConsumerClaimId&&a.GatewayInstanceId==b.GatewayInstanceId&&a.RoutingOwnerFencingToken==b.RoutingOwnerFencingToken&&a.PlacementId==b.PlacementId&&a.ZoneId==b.ZoneId&&a.ZoneName==b.ZoneName&&a.ZoneGeneration==b.ZoneGeneration&&a.AdmissionAttemptId==b.AdmissionAttemptId&&a.AdmissionPurpose==b.AdmissionPurpose&&a.TransferId==b.TransferId&&a.RetirementId==b.RetirementId&&a.RetirementReason==b.RetirementReason&&a.FinalEventSequence==b.FinalEventSequence&&a.ReceiptId==b.ReceiptId;
}
