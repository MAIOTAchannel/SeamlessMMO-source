using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using LiteNetLib;
using LiteNetLib.Layers;

if(args.Contains("--allocation-scope")) { Scenario.CheckAllocationScope();return; }
if(args.Contains("--storage-contract")) { Scenario.CheckStorageContract();return; }
string trace;
while ((trace=Console.ReadLine())!=null) {
    var scenario=new Scenario();
    var steps=new List<string>();
    foreach(char op in trace) {
        steps.Add(scenario.Step(op));
        if(scenario.EpisodeEnded) scenario=new Scenario();
    }
    Console.WriteLine(string.Join(' ',steps));
}
sealed class Capture : PacketLayerBase {
    public List<string> Items=new();
    public Capture():base(0){}
    public override void ProcessInboundPacket(ref IPEndPoint ep,ref byte[] data,ref int length){}
    public override void ProcessOutBoundPacket(ref IPEndPoint ep,ref byte[] data,ref int pos,ref int length) {
        var b=data.AsSpan(pos,length).ToArray();
        // Local IDs and the clock captured inside Connect are implementation-assigned.
        if((b[0]&31)==6){BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(5),Scenario.Time);}
        Items.Add("s"+ep.Port+"."+Convert.ToHexString(b));
        length=0;
    }
}
sealed class Window:IChannelThreeReorderWindowReservation {}
sealed class Reservation:IChannelThreeFragmentReservation {}
sealed class Policy:IChannelThreeFragmentPolicy {
    public int Held,Released,Windows; public bool Expire;
    public bool CanReceive(NetPeer p,DeliveryMethod m)=>true;
    public IChannelThreeReorderWindowReservation TryReserveReorderWindow(NetPeer p){++Windows;return new Window();}
    public IChannelThreeFragmentReservation TryBegin(NetPeer p,ushort id,ushort total,byte[] bytes,int offset,int length){++Held;return new Reservation();}
    public bool TryRetain(IChannelThreeFragmentReservation r,ushort part,int size)=>true;
    public bool TryAllocateCompleted(IChannelThreeFragmentReservation r,int size)=>true;
    public bool IsExpired(IChannelThreeFragmentReservation r)=>Expire;
    public void Release(IChannelThreeFragmentReservation r,ChannelThreeFragmentReleaseReason why){--Held;++Released;}
    public void ReleaseReorderWindow(IChannelThreeReorderWindowReservation r,ChannelThreeFragmentReleaseReason why){--Windows;}
}
sealed class Scenario {
    public const long Time=621355968000000000L;
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
    static readonly Type Lite=typeof(LiteNetPeer),Mgr=typeof(LiteNetManager),Pkt=Lite.Assembly.GetType("LiteNetLib.NetPacket")!;
    static readonly MethodInfo Receive=Mgr.GetMethod("HandleMessageReceived",Flags)!,Update=Lite.GetMethod("Update",Flags)!;
    static readonly ConstructorInfo Make=Pkt.GetConstructor(Flags,null,new[]{typeof(int)},null)!;
    static readonly FieldInfo Raw=Pkt.GetField("RawData",Flags)!,Channels=typeof(NetPeer).GetField("_channels",Flags)!;
    readonly Capture capture=new(); readonly NetManager manager; readonly Policy policy=new();
    readonly IPEndPoint ep=new(IPAddress.Loopback,25001),other=new(IPAddress.Loopback,25002);
    NetPeer peer; LiteNetPeer queuedMigration;int seq,missingAcceptFaults;bool fail,rejectNext;
    public bool EpisodeEnded {get;private set;}
    LiteNetPeer Route(IPEndPoint address) {
        object[] args={address,null};
        var lookup=Mgr.GetMethod("TryGetPeer",Flags,null,new[]{typeof(IPEndPoint),typeof(LiteNetPeer).MakeByRefType()},null)!;
        return (bool)lookup.Invoke(manager,args)!?(LiteNetPeer)args[1]:null;
    }
    public Scenario() {
        var l=new EventBasedNetListener();
        manager=new(l,capture){ChannelsCount=4,AllowPeerAddressChange=true,AutoRecycle=true,SimulatePacketLoss=true,SimulationPacketLossChance=100};
        manager.ConfigureChannelThreeFragmentPolicy(policy);
        Mgr.GetField("_isRunning",Flags)!.SetValue(manager,true);
        l.ConnectionRequestEvent+=r=>{capture.Items.Add("q");if(rejectNext) {r.Reject();peer=(NetPeer)Route(ep);} else peer=r.Accept();};
        l.PeerConnectedEvent+=p=>{capture.Items.Add("c");peer=p;};
        l.PeerDisconnectedEvent+=(p,reason)=>capture.Items.Add("d"+reason.Reason);
        l.NetworkReceiveEvent+=(p,r,ch,method)=>{
            capture.Items.Add("r"+ch+"."+((int)method)+"."+Convert.ToHexString(r.GetRemainingBytes()));
            if(fail && ch==3){fail=false;throw new Exception("injected callback fault");}
        };
        l.PeerAddressChangedEvent+=(p,prev)=>capture.Items.Add("m"+prev.Port);
    }
    public static void CheckStorageContract() {
        var ctor=Lite.GetNestedType("IncomingFragments",BindingFlags.NonPublic)!.GetConstructors(Flags).Single();
        var newAssembly=System.Linq.Expressions.Expression.Lambda<Func<object>>(
            System.Linq.Expressions.Expression.New(ctor,
                System.Linq.Expressions.Expression.Constant(ushort.MaxValue),
                System.Linq.Expressions.Expression.Constant((byte)2),
                System.Linq.Expressions.Expression.Constant(null,ctor.GetParameters()[2].ParameterType))).Compile();
        var newPacket=System.Linq.Expressions.Expression.Lambda<Func<object>>(
            System.Linq.Expressions.Expression.New(Make,System.Linq.Expressions.Expression.Constant(1010))).Compile();
        var field=ctor.DeclaringType!.GetField("Fragments",Flags)!;
        GC.KeepAlive(newAssembly());GC.KeepAlive(newPacket());
        long start=GC.GetAllocatedBytesForCurrentThread();
        var assembly=newAssembly();
        long table=GC.GetAllocatedBytesForCurrentThread()-start;
        start=GC.GetAllocatedBytesForCurrentThread();
        var packet=newPacket();
        long packetBytes=GC.GetAllocatedBytesForCurrentThread()-start;
        ((Array)field.GetValue(assembly)!).SetValue(packet,0);
        Console.WriteLine($"C# x64 assembly including reference array={table}, packet including data={packetBytes}, total={table+packetBytes}");
        GC.KeepAlive(assembly);
        var closing=new Scenario();
        foreach(char op in "ippadA") closing.Step(op);
        if(closing.policy.Windows!=1) throw new Exception("closing activation ledger");
        closing.Step('k');
        var mode=Mgr.GetField("_manualMode",Flags)!;
        mode.SetValue(closing.manager,true);
        closing.manager.ManualUpdate(6001);closing.manager.ManualUpdate(1);
        if(closing.Route(closing.ep)!=null || closing.policy.Windows!=1) throw new Exception("reference removal ledger");
        Console.WriteLine("C# post-shutdown activation: removed, outstanding windows=1");
        var rejected=new Scenario{rejectNext=true};
        rejected.Request(Time);rejected.manager.PollEvents();
        if(rejected.peer.ConnectionState!=ConnectionState.ShutdownRequested) throw new Exception("reject state");
        if(Channels.GetValue(rejected.peer)!=null) throw new Exception("unexpected channel table on reject peer");
        var held=(System.Collections.IDictionary)Lite.GetField("_holdedFragments",Flags)!.GetValue(rejected.peer)!;
        if(held.Count!=0) throw new Exception("unexpected assembly on reject peer");
        Console.WriteLine("C# reject peer: no channel table, no incomplete assembly");
        var ordinary=new Scenario();foreach(char op in "ippd") ordinary.Step(op);
        ordinary.Input(ordinary.ep,new byte[]{129,0,0,2,7,0,0,0,2,0,17});
        var retained=(System.Collections.IDictionary)Lite.GetField("_holdedFragments",Flags)!.GetValue(ordinary.peer)!;
        if(retained.Count!=1) throw new Exception("ordinary closing peer lost fragment");
        Console.WriteLine("C# normal shutdown: one retained assembly");
    }
    public static void CheckAllocationScope() {
        // The isolated test copy injects one exception at a named allocation site.
        // Use the actual receive entry point and log the state of both local assemblies.
        foreach(var site in new[]{"new","part","complete"}) {
            var s=new Scenario();foreach(char op in "ipp") s.Step(op);
            var hook=Lite.Assembly.GetType("LiteNetLib.AllocationObservation",true)!.GetField("Site")!;
            void Part(byte ch,byte id,ushort seq,byte part) {
                var b=new byte[]{129,0,0,ch,id,0,part,0,2,0,(byte)(id+part)};
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1),seq);
                s.Input(s.ep,b);
            }
            var assemblies=(System.Collections.IDictionary)Lite.GetField("_holdedFragments",Flags)!.GetValue(s.peer)!;
            int Parts(ushort id)=>assemblies.Contains(id)?(int)Field(assemblies[id]!,"ReceivedCount"):0;
            // Independent ordered channels keep the healthy assembly's sequence stream independent.
            Part(6,9,0,0);
            if(site!="new") Part(2,7,0,0);
            hook.SetValue(null,site);int retained;
            try {Part(2,7,(ushort)(site=="new"?0:1),(byte)(site=="new"?0:1));throw new Exception("missing injected failure");}
            catch(TargetInvocationException x) when(x.InnerException is OutOfMemoryException) {retained=Parts(7);}
            if(Parts(9)!=1) throw new Exception("sibling assembly changed");
            Part(6,9,1,1);
            // Replay the failed datagram exactly as sent, then try an independent fresh sequence.
            ushort seq=(ushort)(site=="new"?0:1);byte part=(byte)(site=="new"?0:1);
            Part(2,7,seq,part);Part(2,7,(ushort)(seq+1),part);
            s.Step('p');
            Console.WriteLine($"C# fault={site} retained={retained}, after replay={Parts(7)}, sibling={Parts(9)}, events={string.Join(',',s.capture.Items)}");
            int expected=site=="new"?0:site=="part"?1:2;
            if(retained!=expected || Parts(7)!=expected || Parts(9)!=0 || !s.capture.Items.SequenceEqual(new[]{"r1.2.090A"}))
                throw new Exception("unexpected C# allocation recovery");
        }
    }
    static object Field(object instance,string name)=>instance.GetType().GetField(name,Flags)!.GetValue(instance)!;
    long ConnectionTime => peer==null?Time:(long)Lite.GetField("_connectTime",Flags)!.GetValue(peer)!;
    byte Number => peer==null?(byte)0:(byte)Lite.GetField("_connectNum",Flags)!.GetValue(peer)!;
    void Input(IPEndPoint target,byte[] b) {
        var p=Make.Invoke(new object[]{b.Length});
        b.CopyTo((byte[])Raw.GetValue(p)!,0);
        Receive.Invoke(manager,new object[]{p,target});
    }
    void Request(long timestamp, IPEndPoint ep=null) { ep??=this.ep;
        var b=new byte[34];b[0]=6;b[1]=13;b[17]=16;
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(5),timestamp);
        var addr=ep.Serialize();for(int i=0;i<16;i++)b[18+i]=addr[i];
        object[] lookupArgs={ep,null};
        var lookup=Mgr.GetMethod("TryGetPeer",Flags,null,new[]{typeof(IPEndPoint),typeof(LiteNetPeer).MakeByRefType()},null)!;
        var local=(bool)lookup.Invoke(manager,lookupArgs)!?(LiteNetPeer)lookupArgs[1]:null;
        bool missingAccept=local?.ConnectionState==ConnectionState.Connected &&
            (long)Lite.GetField("_connectTime",Flags)!.GetValue(local)! == timestamp &&
            Lite.GetField("_connectAcceptPacket",Flags)!.GetValue(local)==null;
        try {Input(ep,b);}
        catch(TargetInvocationException ex) when(missingAccept && ex.InnerException is NullReferenceException) {
            // Reflection invokes the receive body directly. ReceiveLogic catches this on the socket thread.
            ++missingAcceptFaults;
        }
    }
    string Channel(int index) {
        if(peer==null) return "-";
        var channel=((Array)Channels.GetValue(peer)!).GetValue(index);
        if(channel==null)return "-";
        var slots=(Array)Field(channel,"_pendingPackets");
        int pending=0;
        foreach(var slot in slots) if(Field(slot!,"_packet")!=null) ++pending;
        return string.Join(".",Field(channel,"_localSeqence"),Field(channel,"_remoteSequence"),
            Field(channel,"_localWindowStart"),Field(channel,"_remoteWindowStart"),pending,(bool)Field(channel,"_mustSendAcks")?1:0);
    }
    public string Step(char op) {
        var before=new[]{Route(ep),Route(other)}.OfType<NetPeer>().Distinct().ToArray();
        capture.Items.Clear();
        switch(op) {
        case 'M':manager.MtuOverride=1432;break;
        case 'B':{
            int maximum=65535*(peer.Mtu-10);
            var payload=new byte[maximum+1];
            try { peer.Send(payload,0,DeliveryMethod.ReliableOrdered);throw new Exception("65536 fragments accepted"); }
            catch(TooBigPacketException) {}
            peer.Send(payload,0,maximum,0,DeliveryMethod.ReliableOrdered);
            capture.Items.Add(peer.GetPacketsCountInReliableQueue(0,true).ToString());break;
        }
        case 'I':Request(Time,other);break;
        case 'A':if(peer!=null)capture.Items.Add(manager.ActivateChannelThree(peer)?"W1":"W0");break;
        case 'T':case 'U':case 'W':{
            float ms=op=='T'?501:op=='U'?1:250;
            if(op=='W')System.Threading.Thread.Sleep((int)ms);
            var mode=Mgr.GetField("_manualMode",Flags)!;
            mode.SetValue(manager,true);
            try { manager.ManualUpdate(ms); } finally { mode.SetValue(manager,false); }
            break;
        }
        case 'h':capture.Items.Add("handled"+missingAcceptFaults);break;
        case 'y':manager.Connect(other,"");break;
        case '?': {
            var lookup=Mgr.GetMethod("TryGetPeer",Flags,null,new[]{typeof(IPEndPoint),typeof(LiteNetPeer).MakeByRefType()},null)!;
            foreach(var addr in new[]{ep,other}) {
                object[] args={addr,null};bool found=(bool)lookup.Invoke(manager,args)!;
                capture.Items.Add(!found?"none":ReferenceEquals(args[1],peer)?"current":"prior");
            }break;
        }
        case 'i':Request(Time);break;
        case 'n':Request(ConnectionTime+1);break;
        case 'l':Request(ConnectionTime-1);break;
        case 'p':manager.PollEvents();queuedMigration=null;break;
        case 'o':
            var old=Route(ep);
            bool checkStale=Environment.GetEnvironmentVariable("LNL_DIFF_EPISODES")=="1" && old!=null && ReferenceEquals(old,queuedMigration);
            bool moving=old?.ConnectionState==ConnectionState.EndPointChange;
            peer=manager.Connect(ep,"");
            if(peer?.ConnectionState==ConnectionState.Outgoing) {
                Lite.GetField("_connectTime",Flags)!.SetValue(peer,Time);
                var request=Lite.GetField("_connectRequestPacket",Flags)!.GetValue(peer)!;
                BinaryPrimitives.WriteInt64LittleEndian(((byte[])Raw.GetValue(request)!).AsSpan(5),Time);
            }
            if(checkStale && peer!=null && !ReferenceEquals(peer,old)) {
                var replacement=peer;
                if(!ReferenceEquals(Route(ep),replacement)) throw new Exception("replacement missing before poll");
                manager.PollEvents();
                if(!capture.Items.Remove("m25001") || !ReferenceEquals(Route(ep),moving?null:old) || !ReferenceEquals(Route(other),moving?old:null) ||
                    replacement.ConnectionState!=ConnectionState.Outgoing) throw new Exception("unexpected stale route disposition");
                EpisodeEnded=true;
            }
            break;
        case 'x':
            var accept=new byte[15];accept[0]=7;BinaryPrimitives.WriteInt64LittleEndian(accept.AsSpan(1),ConnectionTime);
            accept[9]=Number;Input(ep,accept);break;
        case 'd':if(peer!=null) manager.DisconnectPeer(peer);break;
        case 'k':Input(ep,new byte[]{14});break;
        case 'm':
            if(peer!=null) {
                var b=new byte[15];b[0]=15;b[9]=Number;b[10]=1;
                BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(1),ConnectionTime);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(11),peer.Id);Input(other,b);
                var source=Route(ep);
                if(source?.ConnectionState==ConnectionState.EndPointChange) queuedMigration=source;
            }break;
        case 'a':if(peer!=null) manager.ActivateChannelThree(peer);break;
        case 'z':if(peer!=null) manager.PurgeChannelThreeFragments(peer);break;
        case 'b':peer?.Send(new byte[]{11},0,DeliveryMethod.ReliableOrdered);break;
        case 'f':case 'g':case 's': {
            bool frag=op!='s';
            var b=new byte[frag?11:5];b[0]=(byte)(1+(Number<<5)+(frag?128:0));b[3]=frag?(byte)14:(byte)2;
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1),(ushort)seq++);
            if(frag){b[4]=9;b[6]=(byte)(op=='g'?1:0);b[8]=2;}b[^1]=117;
            Input(peer==null?ep:new IPEndPoint(peer.Address,peer.Port),b);break;
        }
        case 'v':Input(ep,new byte[]{(byte)(Number<<5),23});break;
        case 'e':policy.Expire=true;goto case 'u';
        case 't':case 'u':
            // Pin the wall-clock resend deadline while the explicit logical clock advances.
            if(peer!=null) {
                foreach(var c in (Array)Channels.GetValue(peer)!) if(c!=null && c.GetType().Name=="ReliableChannel"){
                    var slots=(Array)Field(c,"_pendingPackets");for(int i=0;i<slots.Length;i++) {
                        var slot=slots.GetValue(i)!;
                        if(Field(slot,"_packet")==null)continue;
                        slot.GetType().GetField("_timeStamp",Flags)!.SetValue(slot,DateTime.UtcNow.AddDays(1).Ticks);
                        slots.SetValue(slot,i);
                    }
                }
                Update.Invoke(peer,new object[]{op=='t'?6000f:1f});
            }break;
        case 'j':fail=true;break;
        default:throw new ArgumentException(op.ToString());
        }
        // Normalize only the authorized final-removal cleanup. Check the original retained
        // reservations before releasing them; compare subsequent wire, state and ledger steps.
        foreach(var former in before) {
            if(former.ConnectionState!=ConnectionState.ShutdownRequested && former.ConnectionState!=ConnectionState.Disconnected) continue;
            if(ReferenceEquals(former,Route(ep)) || ReferenceEquals(former,Route(other))) continue;
            var held=(System.Collections.IDictionary)Lite.GetField("_holdedFragments",Flags)!.GetValue(former)!;
            int assemblies=held.Values.Cast<object>().Count(v=>Field(v,"ChannelThreeReservation")!=null);
            var window=typeof(NetPeer).GetField("_channelThreeReorderWindowReservation",Flags)!.GetValue(former);
            if(window==null && assemblies==0) continue;
            var observed=(policy.Held,policy.Released,policy.Windows);
            manager.PurgeChannelThreeFragments(former);
            if(policy.Held!=observed.Held-assemblies || policy.Released!=observed.Released+assemblies ||
                policy.Windows!=observed.Windows-(window!=null?1:0)) throw new Exception("unexpected final-removal disposition");
        }
        if(EpisodeEnded) return "A:"+string.Join(",",capture.Items);
        return $"{(peer==null?0:(int)peer.ConnectionState)}:{peer?.Mtu??0}:{Channel(2)}:{Channel(14)}:{policy.Held}.{policy.Released}:{string.Join(",",capture.Items)}";
    }
}
