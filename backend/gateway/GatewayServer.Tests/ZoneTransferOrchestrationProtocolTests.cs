using Seamless.ZoneTransfer;
using LiteNetLib;
using LiteNetLib.Utils;

namespace GatewayServer.Tests;

public sealed class ZoneTransferOrchestrationProtocolTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void CanonicalVectorBindsDirectionKindIdentityAndPhaseFields()
    {
        ZoneTransferOrchestrationIdentity identity = Identity();
        var commit = new ZoneTransferCommit2Packet { FinalEventSequence = 42, SwitchInputHash = new string('b', 64) };
        ZoneTransferOrchestrationCanonical.Populate(commit, identity);
        commit.Mac = ZoneTransferOrchestrationCanonical.Sign(commit, Key);

        Assert.Equal("13916515f9e21bf7a78e0836a12aa78bd9993f82dfc810269516243b969ab356", commit.Mac);
        Assert.True(ZoneTransferOrchestrationCanonical.Verify(commit, Key));
        Assert.False(ZoneTransferOrchestrationCanonical.Verify(CopyReady(commit), Key));

        foreach (Action<ZoneTransferCommit2Packet> mutate in Mutations())
        {
            ZoneTransferCommit2Packet changed = CopyCommit(commit);
            mutate(changed);
            Assert.False(ZoneTransferOrchestrationCanonical.Verify(changed, Key));
        }
    }

    [Fact]
    public void PopulateAndReadDefensivelyCopyBothTuples()
    {
        ZoneTransferOrchestrationIdentity identity = EvidenceIdentity();
        ZoneTransferDrainBegin2Packet begin = Begin(identity);
        begin.SourceUserId = "mutated";
        Assert.Equal("user", identity.Source.UserId);
        Assert.False(ZoneTransferOrchestrationCanonical.Verify(begin, Key));

        begin = Begin(identity);
        Assert.True(ZoneTransferOrchestrationCanonical.TryReadIdentity(begin, out ZoneTransferOrchestrationIdentity frozen));
        begin.DestinationZoneName = "mutated";
        Assert.Equal("zone-b", frozen.Destination.ZoneName);
    }

    [Fact]
    public void EveryControlHasASeparateDirectionAndKindDomain()
    {
        ZoneTransferOrchestrationIdentity identity = EvidenceIdentity();
        ZoneTransferDrainBegin2Packet begin = Begin(identity);
        var ready = new ZoneTransferDrainReady2Packet { FinalEventSequence = 7 }; ZoneTransferOrchestrationCanonical.Populate(ready, identity); ready.Mac = ZoneTransferOrchestrationCanonical.Sign(ready, Key);
        var abort = new ZoneTransferDrainAbort2Packet(); ZoneTransferOrchestrationCanonical.Populate(abort, identity); abort.Mac = ZoneTransferOrchestrationCanonical.Sign(abort, Key);
        var abortAck = new ZoneTransferDrainAbortAck2Packet { Outcome = "Aborted", AbortReceiptId = Id(30) }; ZoneTransferOrchestrationCanonical.Populate(abortAck, identity); abortAck.Mac = ZoneTransferOrchestrationCanonical.Sign(abortAck, Key);
        var commit = new ZoneTransferCommit2Packet { FinalEventSequence = 7, SwitchInputHash = new string('c',64) }; ZoneTransferOrchestrationCanonical.Populate(commit, identity); commit.Mac = ZoneTransferOrchestrationCanonical.Sign(commit, Key);
        var activated = new ZoneTransferActivated2Packet { FinalEventSequence = 7, SwitchInputHash = new string('c',64), ActivationReceiptId = Id(31) }; ZoneTransferOrchestrationCanonical.Populate(activated, identity); activated.Mac = ZoneTransferOrchestrationCanonical.Sign(activated, Key);
        var applied = new ZoneTransferRetirementApplied2Packet { FinalEventSequence=7,RetirementId=Id(32),SourceRetireReceiptId=Id(33),AppliedId=Id(34) }; ZoneTransferOrchestrationCanonical.Populate(applied,identity);applied.Mac=ZoneTransferOrchestrationCanonical.Sign(applied,Key);
        var appliedReceipt = new ZoneTransferRetirementAppliedReceipt2Packet { FinalEventSequence=7,RetirementId=Id(32),SourceRetireReceiptId=Id(33),AppliedId=Id(34) }; ZoneTransferOrchestrationCanonical.Populate(appliedReceipt,identity);appliedReceipt.Mac=ZoneTransferOrchestrationCanonical.Sign(appliedReceipt,Key);

        Assert.True(ZoneTransferOrchestrationCanonical.Verify(begin,Key)); Assert.True(ZoneTransferOrchestrationCanonical.Verify(ready,Key));
        Assert.True(ZoneTransferOrchestrationCanonical.Verify(abort,Key)); Assert.True(ZoneTransferOrchestrationCanonical.Verify(abortAck,Key));
        Assert.True(ZoneTransferOrchestrationCanonical.Verify(commit,Key)); Assert.True(ZoneTransferOrchestrationCanonical.Verify(activated,Key));
        Assert.True(ZoneTransferOrchestrationCanonical.Verify(applied,Key));Assert.True(ZoneTransferOrchestrationCanonical.Verify(appliedReceipt,Key));
        ready.Mac=begin.Mac; abort.Mac=begin.Mac; commit.Mac=ready.Mac; activated.Mac=commit.Mac;
        appliedReceipt.Mac=applied.Mac;
        Assert.False(ZoneTransferOrchestrationCanonical.Verify(ready,Key)); Assert.False(ZoneTransferOrchestrationCanonical.Verify(abort,Key));
        Assert.False(ZoneTransferOrchestrationCanonical.Verify(commit,Key)); Assert.False(ZoneTransferOrchestrationCanonical.Verify(activated,Key));
        Assert.False(ZoneTransferOrchestrationCanonical.Verify(appliedReceipt,Key));
    }

    [Fact]
    public void DrainBeginBindsRetirementAndTheExactIndependentlySignedHandoff()
    {
        ZoneTransferOrchestrationIdentity identity=EvidenceIdentity();ZoneTransferDrainBegin2Packet begin=Begin(identity);
        Assert.True(ZoneTransferOrchestrationCanonical.TryReadDrainBeginEvidence(begin,Key,out ZoneTransferOrchestrationIdentity frozen,out ZoneTransferSkillHandoffPayload handoff));
        Assert.Equal(identity,frozen);Assert.Equal(identity.HandoffPayloadHash,handoff.PayloadHash());
        foreach(Action<ZoneTransferDrainBegin2Packet> mutate in new Action<ZoneTransferDrainBegin2Packet>[]
        {p=>p.RetirementId=Id(91),p=>p.HandoffPayloadBase64=p.HandoffPayloadBase64[..^1]+(p.HandoffPayloadBase64[^1]=='A'?"B":"A"),p=>p.HandoffMac=new string('0',64),p=>p.SourceAdmissionAttemptId=Id(92),p=>p.DestinationTransferId=Id(93)})
        {ZoneTransferDrainBegin2Packet changed=CopyBegin(begin);mutate(changed);Assert.False(ZoneTransferOrchestrationCanonical.Verify(changed,Key));}
        var identityOnly=new ZoneTransferDrainBegin2Packet();ZoneTransferOrchestrationCanonical.Populate(identityOnly,identity);
        Assert.Throws<InvalidOperationException>(()=>ZoneTransferOrchestrationCanonical.Sign(identityOnly,Key));
        ZoneTransferDrainBegin2Packet invalidInner=CopyBegin(begin);invalidInner.HandoffMac=new string('0',64);
        invalidInner.Mac=RawBeginMac(invalidInner);
        Assert.False(ZoneTransferOrchestrationCanonical.Verify(invalidInner,Key),"a valid outer MAC cannot replace the independently verified inner artifact MAC");
        Assert.Throws<InvalidOperationException>(()=>ZoneTransferOrchestrationCanonical.Sign(invalidInner,Key));
    }

    [Fact]
    public void MaximumDrainBeginRoundTripsWithinTheBoundedProductionWireShape()
    {
        ZoneTransferSkillHandoffPayload payload=MaximumPayload(out ZoneTransferOrchestrationIdentity identity);
        Assert.Equal(ZoneTransferSkillHandoffPayload.MaximumEncodedLength,payload.EncodeBase64().Length);
        ZoneTransferDrainBegin2Packet original=Begin(identity,payload);
        ZoneTransferDrainBegin2Packet received=null!;var processor=new NetPacketProcessor();processor.SubscribeReusable<ZoneTransferDrainBegin2Packet>(p=>received=p);
        var writer=new NetDataWriter();processor.Write(writer,original);
        Assert.InRange(writer.Length,1,Seamless.Networking.BoundedEventChannelCapacity.MaximumSerializedBytes);
        processor.ReadAllPackets(new NetDataReader(writer.Data,0,writer.Length));
        Assert.True(ZoneTransferOrchestrationCanonical.TryReadDrainBeginEvidence(received,Key,out ZoneTransferOrchestrationIdentity frozen,out ZoneTransferSkillHandoffPayload decoded));
        Assert.Equal(identity,frozen);Assert.Equal(payload.PayloadHash(),decoded.PayloadHash());Assert.Equal(original.RetirementId,received.RetirementId);

        ZoneTransferDrainBegin2Packet udpReceived=null!;
        var serverListener=new EventBasedNetListener();var clientListener=new EventBasedNetListener();
        var server=new NetManager(serverListener){AutoRecycle=true,ChannelsCount=3,MtuDiscovery=false,MtuOverride=0};
        var client=new NetManager(clientListener){AutoRecycle=true,ChannelsCount=3,MtuDiscovery=false,MtuOverride=0};
        var receiver=new NetPacketProcessor();receiver.SubscribeReusable<ZoneTransferDrainBegin2Packet>(p=>udpReceived=p);
        serverListener.ConnectionRequestEvent+=request=>request.AcceptIfKey("p3a-max-begin");
        clientListener.NetworkReceiveEvent+=(peer,reader,channel,method)=>
        {if(channel==1&&method==DeliveryMethod.ReliableOrdered)receiver.ReadAllPackets(reader);};
        try
        {
            Assert.True(server.Start(0));Assert.True(client.Start());client.Connect("127.0.0.1",server.LocalPort,"p3a-max-begin");
            Assert.True(SpinWait.SpinUntil(()=>{server.PollEvents();client.PollEvents();return server.ConnectedPeersCount==1&&client.ConnectedPeersCount==1;},TimeSpan.FromSeconds(3)));
            NetPeer peer=Assert.IsType<NetPeer>(server.FirstPeer);peer.Send(writer,1,DeliveryMethod.ReliableOrdered);
            Assert.True(peer.GetPacketsCountInReliableQueue(1,true)>0,"the maximum packet must be retained by the bounded reliable control queue");
            Assert.True(SpinWait.SpinUntil(()=>{server.PollEvents();client.PollEvents();return udpReceived!=null;},TimeSpan.FromSeconds(3)));
            Assert.True(ZoneTransferOrchestrationCanonical.TryReadDrainBeginEvidence(udpReceived,Key,out _,out _));
        }
        finally{client.Stop();server.Stop();}
    }

    [Fact]
    public void StrictBoundsAndPhaseValuesFailClosed()
    {
        ZoneTransferOrchestrationIdentity identity = Identity();
        var ready = new ZoneTransferDrainReady2Packet { FinalEventSequence = -1 }; ZoneTransferOrchestrationCanonical.Populate(ready,identity);
        Assert.Throws<InvalidOperationException>(() => ZoneTransferOrchestrationCanonical.Sign(ready,Key));
        var commit = new ZoneTransferCommit2Packet { FinalEventSequence=1,SwitchInputHash=new string('A',64) }; ZoneTransferOrchestrationCanonical.Populate(commit,identity);
        Assert.False(ZoneTransferOrchestrationCanonical.Verify(commit,Key));
        var ack = new ZoneTransferDrainAbortAck2Packet { Outcome="Ok",AbortReceiptId=Id(33) }; ZoneTransferOrchestrationCanonical.Populate(ack,identity);
        Assert.False(ZoneTransferOrchestrationCanonical.Verify(ack,Key));
        var malformed = Identity(user:"\ud800");
        Assert.False(ZoneTransferOrchestrationCanonical.IsValidIdentity(malformed));
    }

    [Fact]
    public void ConcretePacketRoundTripsThroughProductionSerializer()
    {
        var original=new ZoneTransferActivated2Packet{FinalEventSequence=7,SwitchInputHash=new string('c',64),ActivationReceiptId=Id(31)};
        ZoneTransferOrchestrationCanonical.Populate(original,Identity());original.Mac=ZoneTransferOrchestrationCanonical.Sign(original,Key);
        ZoneTransferActivated2Packet received=null!;var processor=new NetPacketProcessor();processor.SubscribeReusable<ZoneTransferActivated2Packet>(p=>received=p);
        var writer=new NetDataWriter();processor.Write(writer,original);processor.ReadAllPackets(new NetDataReader(writer.Data,0,writer.Length));
        Assert.NotNull(received);Assert.True(ZoneTransferOrchestrationCanonical.Verify(received,Key));Assert.True(ZoneTransferOrchestrationCanonical.TryReadIdentity(received,out ZoneTransferOrchestrationIdentity identity));Assert.Equal(Identity(),identity);
    }

    [Fact]
    public void RetirementAppliedBindsEveryPhaseFieldAndHasAStableVector()
    {
        var applied=new ZoneTransferRetirementApplied2Packet{FinalEventSequence=7,RetirementId=Id(32),SourceRetireReceiptId=Id(33),AppliedId=Id(34)};
        ZoneTransferOrchestrationCanonical.Populate(applied,Identity());applied.Mac=ZoneTransferOrchestrationCanonical.Sign(applied,Key);
        Assert.Equal("280554f202b2f9ee9d946540f49ffbc53cc46e1b34e0d27d28af247881974597",applied.Mac);
        Assert.True(ZoneTransferOrchestrationCanonical.Verify(applied,Key));
        foreach(Action<ZoneTransferRetirementApplied2Packet> mutate in new Action<ZoneTransferRetirementApplied2Packet>[]
        {p=>p.FinalEventSequence++,p=>p.RetirementId=Id(42),p=>p.SourceRetireReceiptId=Id(43),p=>p.AppliedId=Id(44),p=>p.SourceTransferId=Id(45),p=>p.TransferId=Id(46),p=>p.DestinationPlacementId=Id(47)})
        {ZoneTransferRetirementApplied2Packet changed=CopyApplied(applied);mutate(changed);Assert.False(ZoneTransferOrchestrationCanonical.Verify(changed,Key));}
        ZoneTransferRetirementApplied2Packet received=null!;var processor=new NetPacketProcessor();processor.SubscribeReusable<ZoneTransferRetirementApplied2Packet>(p=>received=p);
        var writer=new NetDataWriter();processor.Write(writer,applied);processor.ReadAllPackets(new NetDataReader(writer.Data,0,writer.Length));
        Assert.True(ZoneTransferOrchestrationCanonical.Verify(received,Key));Assert.Equal(applied.AppliedId,received.AppliedId);
    }

    [Fact]
    public void DrainReadyAndCommitMotionHandoffRoundTripWithoutBreakingCanonicalMac()
    {
        ZoneTransferOrchestrationIdentity identity=EvidenceIdentity();
        var ready=new ZoneTransferDrainReady2Packet
        {
            FinalEventSequence=7,
            HasMotionState=true,SpawnX=12.5f,SpawnY=1.25f,SpawnZ=-4.5f,
            VelocityX=3.2f,VelocityY=0f,VelocityZ=-1.5f,
            HasInputState=true,InputX=0.75f,InputY=-0.5f,IsSprinting=true,
            SourceEntityId=42,
        };
        ZoneTransferOrchestrationCanonical.Populate(ready,identity);
        ready.Mac=ZoneTransferOrchestrationCanonical.Sign(ready,Key);

        var commit=new ZoneTransferCommit2Packet
        {
            FinalEventSequence=7,
            SwitchInputHash=new string('c',64),
            HasMotionState=true,SpawnX=112.5f,SpawnY=1.25f,SpawnZ=-4.5f,
            VelocityX=3.2f,VelocityY=0f,VelocityZ=-1.5f,
            HasInputState=true,InputX=0.75f,InputY=-0.5f,IsSprinting=true,
            SourceEntityId=42,
            CatchUpSeconds=0.12f,
        };
        ZoneTransferOrchestrationCanonical.Populate(commit,identity);
        commit.Mac=ZoneTransferOrchestrationCanonical.Sign(commit,Key);

        var processor=new NetPacketProcessor();
        ZoneTransferDrainReady2Packet? decodedReady=null;
        ZoneTransferCommit2Packet? decodedCommit=null;
        processor.SubscribeReusable<ZoneTransferDrainReady2Packet>(p=>decodedReady=p);
        processor.SubscribeReusable<ZoneTransferCommit2Packet>(p=>decodedCommit=p);

        var writer=new NetDataWriter();
        processor.Write(writer,ready);
        processor.Write(writer,commit);
        processor.ReadAllPackets(new NetDataReader(writer.Data,0,writer.Length));

        Assert.NotNull(decodedReady);
        Assert.True(ZoneTransferOrchestrationCanonical.Verify(decodedReady!,Key));
        Assert.True(decodedReady!.HasMotionState);
        Assert.Equal(12.5f,decodedReady.SpawnX);
        Assert.Equal(42,decodedReady.SourceEntityId);
        Assert.True(decodedReady.HasInputState);
        Assert.True(decodedReady.IsSprinting);

        Assert.NotNull(decodedCommit);
        Assert.True(ZoneTransferOrchestrationCanonical.Verify(decodedCommit!,Key));
        Assert.True(decodedCommit!.HasMotionState);
        Assert.Equal(112.5f,decodedCommit.SpawnX);
        Assert.Equal(0.12f,decodedCommit.CatchUpSeconds);
        Assert.Equal(42,decodedCommit.SourceEntityId);
    }

    private static IEnumerable<Action<ZoneTransferCommit2Packet>> Mutations()
    {
        yield return p=>p.ProtocolVersion++;
        yield return p=>p.HandoffId=Id(90); yield return p=>p.TransferId=Id(91); yield return p=>p.HandoffPayloadHash=new string('a',64);
        yield return p=>p.SourceSessionId="session-x"; yield return p=>p.SourceUserId="user-x"; yield return p=>p.SourceAuthSessionId=Id(92);
        yield return p=>p.SourceSessionEpoch++; yield return p=>p.SourceConsumerEpoch++; yield return p=>p.SourceConsumerClaimId=Id(93);
        yield return p=>p.SourceGatewayInstanceId="gateway-x"; yield return p=>p.SourceRoutingOwnerFencingToken++;
        yield return p=>p.SourcePlacementId=Id(94); yield return p=>p.SourceZoneId=Id(95); yield return p=>p.SourceZoneName="zone-x";
        yield return p=>p.SourceZoneGeneration++; yield return p=>p.SourceAdmissionAttemptId=Id(96);
        yield return p=>p.SourceProtocolVersion++; yield return p=>p.SourceAdmissionPurpose="Transfer"; yield return p=>p.SourceTransferId=Id(1);
        yield return p=>p.DestinationProtocolVersion++; yield return p=>p.DestinationSessionId="session-x";yield return p=>p.DestinationUserId="user-x";
        yield return p=>p.DestinationAuthSessionId=Id(80);yield return p=>p.DestinationSessionEpoch++;yield return p=>p.DestinationConsumerEpoch++;
        yield return p=>p.DestinationConsumerClaimId=Id(81);yield return p=>p.DestinationGatewayInstanceId="gateway-x";yield return p=>p.DestinationRoutingOwnerFencingToken++;
        yield return p=>p.DestinationPlacementId=Id(97); yield return p=>p.DestinationZoneId=Id(98); yield return p=>p.DestinationZoneName="zone-x";
        yield return p=>p.DestinationZoneGeneration++; yield return p=>p.DestinationAdmissionAttemptId=Id(99);
        yield return p=>p.DestinationAdmissionPurpose="Initial";yield return p=>p.DestinationTransferId=Id(82);
        yield return p=>p.FinalEventSequence++; yield return p=>p.SwitchInputHash=new string('d',64);
    }

    private static ZoneTransferOrchestrationIdentity Identity(string user="user")
    {
        string transfer=Id(1); return new ZoneTransferOrchestrationIdentity(Id(2),transfer,new string('f',64),
            Tuple(user,"Initial",string.Empty,3,4),Tuple(user,"Transfer",transfer,5,6));
    }
    private static ZoneTransferOrchestrationIdentity EvidenceIdentity()
    {
        string transfer=Id(1),handoffId=Id(2);ZoneTransferAdmissionTuple source=Tuple("user","Initial",string.Empty,3,4),destination=Tuple("user","Transfer",transfer,5,6);
        var payload=new ZoneTransferSkillHandoffPayload(handoffId,transfer,source,destination,Array.Empty<ZoneTransferSkillCooldown>());
        return new ZoneTransferOrchestrationIdentity(handoffId,transfer,payload.PayloadHash(),source,destination);
    }
    private static ZoneTransferDrainBegin2Packet Begin(ZoneTransferOrchestrationIdentity identity,ZoneTransferSkillHandoffPayload? payload=null)
    {
        payload??=new ZoneTransferSkillHandoffPayload(identity.HandoffId,identity.TransferId,identity.Source,identity.Destination,Array.Empty<ZoneTransferSkillCooldown>());
        var packet=new ZoneTransferDrainBegin2Packet{RetirementId=Id(90),HandoffPayloadBase64=payload.EncodeBase64(),HandoffMac=ZoneTransferHandoffSecret.Sign(payload,Key)};
        ZoneTransferOrchestrationCanonical.Populate(packet,identity);packet.Mac=ZoneTransferOrchestrationCanonical.Sign(packet,Key);return packet;
    }
    private static ZoneTransferSkillHandoffPayload MaximumPayload(out ZoneTransferOrchestrationIdentity identity)
    {
        string transfer=Id(1),handoffId=Id(2);ZoneTransferAdmissionTuple source=Tuple("user","Initial",string.Empty,3,4),destination=Tuple("user","Transfer",transfer,5,6);
        var baseCooldowns=Enumerable.Range(0,256).Select(i=>new ZoneTransferSkillCooldown($"{i:000}:",1)).ToArray();
        var baseline=new ZoneTransferSkillHandoffPayload(handoffId,transfer,source,destination,baseCooldowns);int remaining=12*1024-baseline.CanonicalBytes().Length;
        var cooldowns=new ZoneTransferSkillCooldown[baseCooldowns.Length];
        for(int i=0;i<cooldowns.Length;i++){int extra=Math.Min(124,remaining);remaining-=extra;cooldowns[i]=new ZoneTransferSkillCooldown(baseCooldowns[i].SkillId+new string('x',extra),1);}
        if(remaining!=0)throw new InvalidOperationException("The maximum handoff fixture cannot fill the wire bound.");
        var payload=new ZoneTransferSkillHandoffPayload(handoffId,transfer,source,destination,cooldowns);
        identity=new ZoneTransferOrchestrationIdentity(handoffId,transfer,payload.PayloadHash(),source,destination);return payload;
    }
    private static ZoneTransferAdmissionTuple Tuple(string user,string purpose,string transfer,int placement,int zone)=>new(2,"session",user,Id(10),11,12,Id(13),"gateway",14,Id(placement),Id(zone),zone==4?"zone-a":"zone-b",15,Id(placement+20),purpose,transfer);
    private static string Id(int n)=>$"00000000-0000-0000-0000-{n:000000000000}";
    private static ZoneTransferCommit2Packet CopyCommit(ZoneTransferCommit2Packet p){var x=new ZoneTransferCommit2Packet{FinalEventSequence=p.FinalEventSequence,SwitchInputHash=p.SwitchInputHash};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x;}
    private static ZoneTransferDrainReady2Packet CopyReady(ZoneTransferCommit2Packet p){var x=new ZoneTransferDrainReady2Packet{FinalEventSequence=p.FinalEventSequence};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x;}
    private static ZoneTransferRetirementApplied2Packet CopyApplied(ZoneTransferRetirementApplied2Packet p){var x=new ZoneTransferRetirementApplied2Packet{FinalEventSequence=p.FinalEventSequence,RetirementId=p.RetirementId,SourceRetireReceiptId=p.SourceRetireReceiptId,AppliedId=p.AppliedId};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x;}
    private static ZoneTransferDrainBegin2Packet CopyBegin(ZoneTransferDrainBegin2Packet p){var x=new ZoneTransferDrainBegin2Packet{RetirementId=p.RetirementId,HandoffPayloadBase64=p.HandoffPayloadBase64,HandoffMac=p.HandoffMac};ZoneTransferOrchestrationCanonical.CopyIdentity(p,x);return x;}
    private static string RawBeginMac(ZoneTransferDrainBegin2Packet p)
    {
        using var hmac=new System.Security.Cryptography.HMACSHA256(Key);
        return Convert.ToHexString(hmac.ComputeHash(ZoneTransferOrchestrationCanonical.CanonicalBytes(p,
            ZoneTransferOrchestrationCanonical.GatewayToSource,ZoneTransferOrchestrationCanonical.DrainBegin,
            retirementId:p.RetirementId,handoffPayloadBase64:p.HandoffPayloadBase64,handoffMac:p.HandoffMac))).ToLowerInvariant();
    }
}
