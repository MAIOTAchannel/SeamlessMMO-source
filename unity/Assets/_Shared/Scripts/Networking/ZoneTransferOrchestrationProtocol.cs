using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.ZoneTransfer
{
    public abstract class ZoneTransferOrchestrationPacket
    {
        public int ProtocolVersion { get; set; } = ZoneTransferOrchestrationCanonical.WireProtocolVersion;
        public string HandoffId { get; set; } = string.Empty;
        public string TransferId { get; set; } = string.Empty;
        public string HandoffPayloadHash { get; set; } = string.Empty;
        public int SourceProtocolVersion { get; set; } public string SourceSessionId { get; set; }=string.Empty; public string SourceUserId { get; set; }=string.Empty;
        public string SourceAuthSessionId { get; set; }=string.Empty; public long SourceSessionEpoch { get; set; } public long SourceConsumerEpoch { get; set; }
        public string SourceConsumerClaimId { get; set; }=string.Empty; public string SourceGatewayInstanceId { get; set; }=string.Empty; public long SourceRoutingOwnerFencingToken { get; set; }
        public string SourcePlacementId { get; set; }=string.Empty; public string SourceZoneId { get; set; }=string.Empty; public string SourceZoneName { get; set; }=string.Empty;
        public long SourceZoneGeneration { get; set; } public string SourceAdmissionAttemptId { get; set; }=string.Empty; public string SourceAdmissionPurpose { get; set; }=string.Empty; public string SourceTransferId { get; set; }=string.Empty;
        public int DestinationProtocolVersion { get; set; } public string DestinationSessionId { get; set; }=string.Empty; public string DestinationUserId { get; set; }=string.Empty;
        public string DestinationAuthSessionId { get; set; }=string.Empty; public long DestinationSessionEpoch { get; set; } public long DestinationConsumerEpoch { get; set; }
        public string DestinationConsumerClaimId { get; set; }=string.Empty; public string DestinationGatewayInstanceId { get; set; }=string.Empty; public long DestinationRoutingOwnerFencingToken { get; set; }
        public string DestinationPlacementId { get; set; }=string.Empty; public string DestinationZoneId { get; set; }=string.Empty; public string DestinationZoneName { get; set; }=string.Empty;
        public long DestinationZoneGeneration { get; set; } public string DestinationAdmissionAttemptId { get; set; }=string.Empty; public string DestinationAdmissionPurpose { get; set; }=string.Empty; public string DestinationTransferId { get; set; }=string.Empty;
        public string Mac { get; set; } = string.Empty;
    }

    public sealed class ZoneTransferDrainBegin2Packet : ZoneTransferOrchestrationPacket
    {
        public string RetirementId { get; set; } = string.Empty;
        public string HandoffPayloadBase64 { get; set; } = string.Empty;
        public string HandoffMac { get; set; } = string.Empty;
    }
    public sealed class ZoneTransferDrainReady2Packet : ZoneTransferOrchestrationPacket
    {
        public long FinalEventSequence { get; set; }
        public bool HasMotionState { get; set; }
        public float SpawnX { get; set; }
        public float SpawnY { get; set; }
        public float SpawnZ { get; set; }
        public float VelocityX { get; set; }
        public float VelocityY { get; set; }
        public float VelocityZ { get; set; }
        public bool HasInputState { get; set; }
        public float InputX { get; set; }
        public float InputY { get; set; }
        public bool IsSprinting { get; set; }
        public int SourceEntityId { get; set; } = -1;
    }
    public sealed class ZoneTransferDrainAbort2Packet : ZoneTransferOrchestrationPacket { }
    public sealed class ZoneTransferDrainAbortAck2Packet : ZoneTransferOrchestrationPacket
    {
        public string Outcome { get; set; } = string.Empty;
        public string AbortReceiptId { get; set; } = string.Empty;
    }
    public sealed class ZoneTransferCommit2Packet : ZoneTransferOrchestrationPacket
    {
        public long FinalEventSequence { get; set; }
        public string SwitchInputHash { get; set; } = string.Empty;
        public bool HasMotionState { get; set; }
        public float SpawnX { get; set; }
        public float SpawnY { get; set; }
        public float SpawnZ { get; set; }
        public float VelocityX { get; set; }
        public float VelocityY { get; set; }
        public float VelocityZ { get; set; }
        public bool HasInputState { get; set; }
        public float InputX { get; set; }
        public float InputY { get; set; }
        public bool IsSprinting { get; set; }
        public int SourceEntityId { get; set; } = -1;
        public float CatchUpSeconds { get; set; }
    }
    public sealed class ZoneTransferActivated2Packet : ZoneTransferOrchestrationPacket
    {
        public long FinalEventSequence { get; set; }
        public string SwitchInputHash { get; set; } = string.Empty;
        public string ActivationReceiptId { get; set; } = string.Empty;
    }
    public sealed class ZoneTransferRetirementApplied2Packet : ZoneTransferOrchestrationPacket
    {
        public long FinalEventSequence { get; set; }
        public string RetirementId { get; set; } = string.Empty;
        public string SourceRetireReceiptId { get; set; } = string.Empty;
        public string AppliedId { get; set; } = string.Empty;
    }
    public sealed class ZoneTransferRetirementAppliedReceipt2Packet : ZoneTransferOrchestrationPacket
    {
        public long FinalEventSequence { get; set; }
        public string RetirementId { get; set; } = string.Empty;
        public string SourceRetireReceiptId { get; set; } = string.Empty;
        public string AppliedId { get; set; } = string.Empty;
    }

    public sealed class ZoneTransferOrchestrationIdentity : IEquatable<ZoneTransferOrchestrationIdentity>
    {
        public ZoneTransferOrchestrationIdentity(string handoffId, string transferId, string handoffPayloadHash,
            ZoneTransferAdmissionTuple source, ZoneTransferAdmissionTuple destination)
        {
            HandoffId = handoffId; TransferId = transferId; HandoffPayloadHash = handoffPayloadHash;
            Source = source == null ? null : source.Copy(); Destination = destination == null ? null : destination.Copy();
        }
        public string HandoffId { get; }
        public string TransferId { get; }
        public string HandoffPayloadHash { get; }
        public ZoneTransferAdmissionTuple Source { get; }
        public ZoneTransferAdmissionTuple Destination { get; }
        public ZoneTransferOrchestrationIdentity Copy() => new ZoneTransferOrchestrationIdentity(HandoffId, TransferId, HandoffPayloadHash, Source, Destination);
        public bool Equals(ZoneTransferOrchestrationIdentity other) => other != null && HandoffId == other.HandoffId && TransferId == other.TransferId &&
            HandoffPayloadHash == other.HandoffPayloadHash && Equals(Source, other.Source) && Equals(Destination, other.Destination);
        public override bool Equals(object obj) => Equals(obj as ZoneTransferOrchestrationIdentity);
        public override int GetHashCode() => (HandoffId ?? string.Empty).GetHashCode() ^ (TransferId ?? string.Empty).GetHashCode();
    }

    public static class ZoneTransferOrchestrationCanonical
    {
        public const string Domain = "seamless-zone-transfer-orchestration-v1";
        public const int WireProtocolVersion = 2;
        public const int CanonicalFormatVersion = 1;
        public const string GatewayToSource = "GatewayToSource", SourceToGateway = "SourceToGateway";
        public const string GatewayToDestination = "GatewayToDestination", DestinationToGateway = "DestinationToGateway";
        public const string DrainBegin = "DrainBegin", DrainReady = "DrainReady", DrainAbort = "DrainAbort", DrainAbortAck = "DrainAbortAck";
        public const string Commit = "Commit", Activated = "Activated";
        public const string RetirementApplied = "RetirementApplied", RetirementAppliedReceipt = "RetirementAppliedReceipt";

        public static void Populate(ZoneTransferOrchestrationPacket packet, ZoneTransferOrchestrationIdentity identity)
        {
            if (packet == null) throw new ArgumentNullException(nameof(packet));
            if (!IsValidIdentity(identity)) throw new ArgumentException("Invalid transfer orchestration identity.", nameof(identity));
            packet.ProtocolVersion = WireProtocolVersion; packet.HandoffId = identity.HandoffId; packet.TransferId = identity.TransferId;
            packet.HandoffPayloadHash = identity.HandoffPayloadHash; WritePacketTuple(packet,identity.Source,true);WritePacketTuple(packet,identity.Destination,false);
        }

        public static bool TryReadIdentity(ZoneTransferOrchestrationPacket packet, out ZoneTransferOrchestrationIdentity identity)
        {
            identity = null;
            if (packet == null || packet.ProtocolVersion != WireProtocolVersion || !TryReadTuple(packet,true,out ZoneTransferAdmissionTuple source) ||
                !TryReadTuple(packet,false,out ZoneTransferAdmissionTuple destination)) return false;
            var candidate = new ZoneTransferOrchestrationIdentity(packet.HandoffId, packet.TransferId, packet.HandoffPayloadHash, source, destination);
            if (!IsValidIdentity(candidate)) return false;
            identity = candidate; return true;
        }

        public static bool IsValidIdentity(ZoneTransferOrchestrationIdentity identity)
        {
            if (identity == null || !CanonicalGuid(identity.HandoffId) || !CanonicalGuid(identity.TransferId) || !LowerSha256(identity.HandoffPayloadHash) ||
                !ZoneTransferSkillHandoffPayload.ValidTuple(identity.Source) || !ZoneTransferSkillHandoffPayload.ValidTuple(identity.Destination)) return false;
            return new ZoneTransferSkillHandoffPayload(identity.HandoffId, identity.TransferId, identity.Source, identity.Destination,
                Array.Empty<ZoneTransferSkillCooldown>()).IsValid(out _);
        }

        public static string Sign(ZoneTransferDrainBegin2Packet p, byte[] k)
        {
            if (!TryValidateDrainBeginEvidence(p,k,out _,out _)) throw new InvalidOperationException("Invalid transfer drain Begin evidence.");
            return SignCore(p,k,GatewayToSource,DrainBegin,retirementId:p.RetirementId,
                handoffPayloadBase64:p.HandoffPayloadBase64,handoffMac:p.HandoffMac);
        }
        public static string Sign(ZoneTransferDrainReady2Packet p, byte[] k) => SignCore(p,k,SourceToGateway,DrainReady,p.FinalEventSequence);
        public static string Sign(ZoneTransferDrainAbort2Packet p, byte[] k) => SignCore(p,k,GatewayToSource,DrainAbort);
        public static string Sign(ZoneTransferDrainAbortAck2Packet p, byte[] k) => SignCore(p,k,SourceToGateway,DrainAbortAck,null,null,p.AbortReceiptId,p.Outcome);
        public static string Sign(ZoneTransferCommit2Packet p, byte[] k) => SignCore(p,k,GatewayToDestination,Commit,p.FinalEventSequence,p.SwitchInputHash);
        public static string Sign(ZoneTransferActivated2Packet p, byte[] k) => SignCore(p,k,DestinationToGateway,Activated,p.FinalEventSequence,p.SwitchInputHash,p.ActivationReceiptId);
        public static string Sign(ZoneTransferRetirementApplied2Packet p, byte[] k) => SignCore(p,k,SourceToGateway,RetirementApplied,p.FinalEventSequence,null,null,null,p.RetirementId,p.SourceRetireReceiptId,p.AppliedId);
        public static string Sign(ZoneTransferRetirementAppliedReceipt2Packet p, byte[] k) => SignCore(p,k,GatewayToSource,RetirementAppliedReceipt,p.FinalEventSequence,null,null,null,p.RetirementId,p.SourceRetireReceiptId,p.AppliedId);

        public static bool Verify(ZoneTransferDrainBegin2Packet p, byte[] k) =>
            TryReadDrainBeginEvidence(p,k,out _,out _);
        public static bool Verify(ZoneTransferDrainReady2Packet p, byte[] k) => p != null && p.FinalEventSequence >= 0 && VerifyCore(p,k,SourceToGateway,DrainReady,p.FinalEventSequence);
        public static bool Verify(ZoneTransferDrainAbort2Packet p, byte[] k) => VerifyCore(p,k,GatewayToSource,DrainAbort);
        public static bool Verify(ZoneTransferDrainAbortAck2Packet p, byte[] k) => p != null && p.Outcome == "Aborted" && CanonicalGuid(p.AbortReceiptId) && VerifyCore(p,k,SourceToGateway,DrainAbortAck,null,null,p.AbortReceiptId,p.Outcome);
        public static bool Verify(ZoneTransferCommit2Packet p, byte[] k) => p != null && p.FinalEventSequence >= 0 && LowerSha256(p.SwitchInputHash) && VerifyCore(p,k,GatewayToDestination,Commit,p.FinalEventSequence,p.SwitchInputHash);
        public static bool Verify(ZoneTransferActivated2Packet p, byte[] k) => p != null && p.FinalEventSequence >= 0 && LowerSha256(p.SwitchInputHash) && CanonicalGuid(p.ActivationReceiptId) && VerifyCore(p,k,DestinationToGateway,Activated,p.FinalEventSequence,p.SwitchInputHash,p.ActivationReceiptId);
        public static bool Verify(ZoneTransferRetirementApplied2Packet p, byte[] k) => p != null && p.FinalEventSequence >= 0 && CanonicalGuid(p.RetirementId) && CanonicalGuid(p.SourceRetireReceiptId) && CanonicalGuid(p.AppliedId) && VerifyCore(p,k,SourceToGateway,RetirementApplied,p.FinalEventSequence,null,null,null,p.RetirementId,p.SourceRetireReceiptId,p.AppliedId);
        public static bool Verify(ZoneTransferRetirementAppliedReceipt2Packet p, byte[] k) => p != null && p.FinalEventSequence >= 0 && CanonicalGuid(p.RetirementId) && CanonicalGuid(p.SourceRetireReceiptId) && CanonicalGuid(p.AppliedId) && VerifyCore(p,k,GatewayToSource,RetirementAppliedReceipt,p.FinalEventSequence,null,null,null,p.RetirementId,p.SourceRetireReceiptId,p.AppliedId);

        public static bool TryReadDrainBeginEvidence(ZoneTransferDrainBegin2Packet packet, byte[] key,
            out ZoneTransferOrchestrationIdentity identity, out ZoneTransferSkillHandoffPayload handoff)
        {
            identity = null; handoff = null;
            if (!TryValidateDrainBeginShape(packet,key,out ZoneTransferOrchestrationIdentity outerIdentity) ||
                !VerifyCore(packet,key,GatewayToSource,DrainBegin,retirementId:packet.RetirementId,
                    handoffPayloadBase64:packet.HandoffPayloadBase64,handoffMac:packet.HandoffMac) ||
                !TryValidateDrainBeginArtifact(packet,key,outerIdentity,out handoff))
            {
                identity = null; handoff = null; return false;
            }
            identity = outerIdentity;
            return true;
        }

        public static byte[] CanonicalBytes(ZoneTransferOrchestrationPacket packet, string direction, string kind,
            long? finalEventSequence = null, string switchInputHash = null, string receiptId = null, string outcome = null,
            string retirementId = null, string sourceRetireReceiptId = null, string appliedId = null,
            string handoffPayloadBase64 = null, string handoffMac = null)
        {
            if (!TryReadIdentity(packet, out ZoneTransferOrchestrationIdentity identity) || !ValidDirectionKind(direction,kind) ||
                finalEventSequence.HasValue && finalEventSequence.Value < 0 || switchInputHash != null && !LowerSha256(switchInputHash) ||
                receiptId != null && !CanonicalGuid(receiptId) || outcome != null && outcome != "Aborted" ||
                retirementId != null && !CanonicalGuid(retirementId) || sourceRetireReceiptId != null && !CanonicalGuid(sourceRetireReceiptId) ||
                appliedId != null && !CanonicalGuid(appliedId) || handoffPayloadBase64 != null &&
                (handoffPayloadBase64.Length == 0 || handoffPayloadBase64.Length > ZoneTransferSkillHandoffPayload.MaximumEncodedLength) ||
                handoffMac != null && !LowerSha256(handoffMac))
                throw new InvalidOperationException("Invalid transfer orchestration packet.");
            using (var stream = new MemoryStream())
            {
                WriteString(stream,Domain);WriteInt32(stream,CanonicalFormatVersion);WriteInt32(stream,packet.ProtocolVersion);WriteString(stream,direction);WriteString(stream,kind);
                WriteString(stream,identity.HandoffId);WriteString(stream,identity.TransferId);WriteString(stream,identity.HandoffPayloadHash);
                WriteTuple(stream,identity.Source);WriteTuple(stream,identity.Destination);
                if(finalEventSequence.HasValue)WriteInt64(stream,finalEventSequence.Value);
                if(switchInputHash!=null)WriteString(stream,switchInputHash);if(receiptId!=null)WriteString(stream,receiptId);if(outcome!=null)WriteString(stream,outcome);
                if(retirementId!=null)WriteString(stream,retirementId);if(sourceRetireReceiptId!=null)WriteString(stream,sourceRetireReceiptId);if(appliedId!=null)WriteString(stream,appliedId);
                if(handoffPayloadBase64!=null)WriteString(stream,handoffPayloadBase64);if(handoffMac!=null)WriteString(stream,handoffMac);
                return stream.ToArray();
            }
        }

        public static bool LowerSha256(string value){if(value==null||value.Length!=64)return false;foreach(char c in value)if(!(c>='0'&&c<='9'||c>='a'&&c<='f'))return false;return true;}
        public static bool CanonicalGuid(string value)=>ZoneTransferSkillHandoffPayload.CanonicalGuid(value);
        public static bool TryReadTuple(ZoneTransferOrchestrationPacket p,bool source,out ZoneTransferAdmissionTuple t){t=null;if(p==null)return false;t=source?new ZoneTransferAdmissionTuple(p.SourceProtocolVersion,p.SourceSessionId,p.SourceUserId,p.SourceAuthSessionId,p.SourceSessionEpoch,p.SourceConsumerEpoch,p.SourceConsumerClaimId,p.SourceGatewayInstanceId,p.SourceRoutingOwnerFencingToken,p.SourcePlacementId,p.SourceZoneId,p.SourceZoneName,p.SourceZoneGeneration,p.SourceAdmissionAttemptId,p.SourceAdmissionPurpose,p.SourceTransferId):new ZoneTransferAdmissionTuple(p.DestinationProtocolVersion,p.DestinationSessionId,p.DestinationUserId,p.DestinationAuthSessionId,p.DestinationSessionEpoch,p.DestinationConsumerEpoch,p.DestinationConsumerClaimId,p.DestinationGatewayInstanceId,p.DestinationRoutingOwnerFencingToken,p.DestinationPlacementId,p.DestinationZoneId,p.DestinationZoneName,p.DestinationZoneGeneration,p.DestinationAdmissionAttemptId,p.DestinationAdmissionPurpose,p.DestinationTransferId);return ZoneTransferSkillHandoffPayload.ValidTuple(t);}
        public static void CopyIdentity(ZoneTransferOrchestrationPacket from,ZoneTransferOrchestrationPacket to){to.ProtocolVersion=from.ProtocolVersion;to.HandoffId=from.HandoffId;to.TransferId=from.TransferId;to.HandoffPayloadHash=from.HandoffPayloadHash;if(TryReadTuple(from,true,out ZoneTransferAdmissionTuple s))WritePacketTuple(to,s,true);if(TryReadTuple(from,false,out ZoneTransferAdmissionTuple d))WritePacketTuple(to,d,false);to.Mac=from.Mac;}
        private static void WritePacketTuple(ZoneTransferOrchestrationPacket p,ZoneTransferAdmissionTuple t,bool s){if(s){p.SourceProtocolVersion=t.ProtocolVersion;p.SourceSessionId=t.SessionId;p.SourceUserId=t.UserId;p.SourceAuthSessionId=t.AuthSessionId;p.SourceSessionEpoch=t.SessionEpoch;p.SourceConsumerEpoch=t.ConsumerEpoch;p.SourceConsumerClaimId=t.ConsumerClaimId;p.SourceGatewayInstanceId=t.GatewayInstanceId;p.SourceRoutingOwnerFencingToken=t.RoutingOwnerFencingToken;p.SourcePlacementId=t.PlacementId;p.SourceZoneId=t.ZoneId;p.SourceZoneName=t.ZoneName;p.SourceZoneGeneration=t.ZoneGeneration;p.SourceAdmissionAttemptId=t.AdmissionAttemptId;p.SourceAdmissionPurpose=t.AdmissionPurpose;p.SourceTransferId=t.TransferId;}else{p.DestinationProtocolVersion=t.ProtocolVersion;p.DestinationSessionId=t.SessionId;p.DestinationUserId=t.UserId;p.DestinationAuthSessionId=t.AuthSessionId;p.DestinationSessionEpoch=t.SessionEpoch;p.DestinationConsumerEpoch=t.ConsumerEpoch;p.DestinationConsumerClaimId=t.ConsumerClaimId;p.DestinationGatewayInstanceId=t.GatewayInstanceId;p.DestinationRoutingOwnerFencingToken=t.RoutingOwnerFencingToken;p.DestinationPlacementId=t.PlacementId;p.DestinationZoneId=t.ZoneId;p.DestinationZoneName=t.ZoneName;p.DestinationZoneGeneration=t.ZoneGeneration;p.DestinationAdmissionAttemptId=t.AdmissionAttemptId;p.DestinationAdmissionPurpose=t.AdmissionPurpose;p.DestinationTransferId=t.TransferId;}}

        private static string SignCore(ZoneTransferOrchestrationPacket p,byte[] key,string direction,string kind,long? final=null,string hash=null,string receipt=null,string outcome=null,string retirementId=null,string sourceRetireReceiptId=null,string appliedId=null,string handoffPayloadBase64=null,string handoffMac=null){if(key==null||key.Length!=32)throw new ArgumentException("A 32-byte key is required.",nameof(key));using(var h=new HMACSHA256((byte[])key.Clone()))return LowerHex(h.ComputeHash(CanonicalBytes(p,direction,kind,final,hash,receipt,outcome,retirementId,sourceRetireReceiptId,appliedId,handoffPayloadBase64,handoffMac)));}
        private static bool VerifyCore(ZoneTransferOrchestrationPacket p,byte[] key,string direction,string kind,long? final=null,string hash=null,string receipt=null,string outcome=null,string retirementId=null,string sourceRetireReceiptId=null,string appliedId=null,string handoffPayloadBase64=null,string handoffMac=null){if(p==null||key==null||key.Length!=32||!LowerSha256(p.Mac))return false;string expected;try{expected=SignCore(p,key,direction,kind,final,hash,receipt,outcome,retirementId,sourceRetireReceiptId,appliedId,handoffPayloadBase64,handoffMac);}catch(Exception e)when(e is InvalidOperationException||e is ArgumentException||e is EncoderFallbackException){return false;}int d=expected.Length^p.Mac.Length;for(int i=0;i<Math.Min(expected.Length,p.Mac.Length);i++)d|=expected[i]^p.Mac[i];return d==0;}
        private static bool TryValidateDrainBeginEvidence(ZoneTransferDrainBegin2Packet p,byte[] key,
            out ZoneTransferOrchestrationIdentity identity,out ZoneTransferSkillHandoffPayload handoff)
        {
            identity=null;handoff=null;
            return TryValidateDrainBeginShape(p,key,out identity) &&
                TryValidateDrainBeginArtifact(p,key,identity,out handoff);
        }
        private static bool TryValidateDrainBeginShape(ZoneTransferDrainBegin2Packet p,byte[] key,
            out ZoneTransferOrchestrationIdentity identity)
        {
            identity=null;
            return p!=null&&key!=null&&key.Length==32&&CanonicalGuid(p.RetirementId)&&LowerSha256(p.HandoffMac)&&
                p.HandoffPayloadBase64!=null&&p.HandoffPayloadBase64.Length>0&&
                p.HandoffPayloadBase64.Length<=ZoneTransferSkillHandoffPayload.MaximumEncodedLength&&TryReadIdentity(p,out identity);
        }
        private static bool TryValidateDrainBeginArtifact(ZoneTransferDrainBegin2Packet p,byte[] key,
            ZoneTransferOrchestrationIdentity identity,out ZoneTransferSkillHandoffPayload handoff)
        {
            handoff=null;
            if(!ZoneTransferSkillHandoffPayload.TryDecodeBase64(p.HandoffPayloadBase64,out handoff)||handoff==null||
                handoff.HandoffId!=identity.HandoffId||handoff.TransferId!=identity.TransferId||
                handoff.PayloadHash()!=identity.HandoffPayloadHash||!handoff.Source.Equals(identity.Source)||!handoff.Destination.Equals(identity.Destination)||
                !ZoneTransferHandoffSecret.Verify(handoff,p.HandoffMac,key))
            {handoff=null;return false;}
            return true;
        }
        private static bool ValidDirectionKind(string d,string k)=>(d==GatewayToSource&&(k==DrainBegin||k==DrainAbort||k==RetirementAppliedReceipt))||(d==SourceToGateway&&(k==DrainReady||k==DrainAbortAck||k==RetirementApplied))||(d==GatewayToDestination&&k==Commit)||(d==DestinationToGateway&&k==Activated);
        private static void WriteTuple(Stream s,ZoneTransferAdmissionTuple t){WriteInt32(s,t.ProtocolVersion);WriteString(s,t.SessionId);WriteString(s,t.UserId);WriteString(s,t.AuthSessionId);WriteInt64(s,t.SessionEpoch);WriteInt64(s,t.ConsumerEpoch);WriteString(s,t.ConsumerClaimId);WriteString(s,t.GatewayInstanceId);WriteInt64(s,t.RoutingOwnerFencingToken);WriteString(s,t.PlacementId);WriteString(s,t.ZoneId);WriteString(s,t.ZoneName);WriteInt64(s,t.ZoneGeneration);WriteString(s,t.AdmissionAttemptId);WriteString(s,t.AdmissionPurpose);WriteString(s,t.TransferId);}
        private static void WriteString(Stream s,string v){byte[] b=new UTF8Encoding(false,true).GetBytes(v);WriteInt32(s,b.Length);s.Write(b,0,b.Length);}
        private static void WriteInt32(Stream s,int v){byte[] b={(byte)(v>>24),(byte)(v>>16),(byte)(v>>8),(byte)v};s.Write(b,0,4);}
        private static void WriteInt64(Stream s,long v){byte[] b=new byte[8];for(int i=7;i>=0;i--){b[i]=(byte)v;v>>=8;}s.Write(b,0,8);}
        private static string LowerHex(byte[] bytes){var b=new StringBuilder(bytes.Length*2);foreach(byte v in bytes)b.Append(v.ToString("x2",CultureInfo.InvariantCulture));return b.ToString();}
    }
}
