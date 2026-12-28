using LiteNetLib;
using System.Diagnostics;
using System.Buffers.Binary;

if (args[0] == "relay") {
    int targetPort = int.Parse(args[1]);
    using var front = new System.Net.Sockets.UdpClient(
        new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, targetPort + 2));
    System.Net.Sockets.UdpClient Upstream() {
        var socket = new System.Net.Sockets.UdpClient();
        socket.Connect("127.0.0.1", targetPort);
        return socket;
    }
    var back = Upstream();
    var client = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0);
    var origin = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, targetPort);
    var clock = Stopwatch.StartNew();
    long changeAt = long.MaxValue;
    bool changed = false;
    while (true) {
        if (front.Available > 0) {
            var data = front.Receive(ref client);
            if (!changed && clock.ElapsedMilliseconds >= changeAt) {
                var previous = back;
                back = Upstream();
                previous.Close();
                changed = true;
            }
            back.Send(data);
        }
        if (back.Available > 0) {
            var data = back.Receive(ref origin);
            if ((data[0] & 31) == 7 && changeAt == long.MaxValue)
                changeAt = clock.ElapsedMilliseconds + 500;
            front.Send(data, client);
        }
        Thread.Sleep(1);
    }
}
bool server = args[0] == "server";
int port = int.Parse(args[1]);
string mode = args[2];
var listener = new EventBasedNetListener();
var net =
    new NetManager(listener) { AllowPeerAddressChange = true, MtuDiscovery = mode != "fixed-mtu", ChannelsCount = 4,
                               DisconnectTimeout = 2500, AutoRecycle = true };
net.ConfigureChannelThreeFragmentPolicy(new Policy());
if (mode == "loss") {
    net.SimulateLatency = true;
    net.SimulatePacketLoss = true;
    net.SimulationPacketLossChance = 8;
    net.SimulationMinLatency = 3;
    net.SimulationMaxLatency = 35;
}
NetPeer remote = null;
int sent = 0, received = 0, connects = 0;
bool migrated = false;
listener.PeerAddressChangedEvent += (p, old) => migrated = old.Port != p.Port;
const int wrapTotal=40000;
var wrapSeen=new bool[wrapTotal]; int wrapReceived=0, wrapLatest=-1, wrapLatestCount=0;
if(mode=="wrap") net.UpdateTime=3;
var unordered = new HashSet<int>();
int latest = -1;
int[] expected = { 0, 1, 2, 3 };
bool finished = false, unreliable = false, sequenced = false, disconnecting = false;
long next = 0;
var timer = Stopwatch.StartNew();
listener.ConnectionRequestEvent += r => r.AcceptIfKey("interop");
listener.PeerConnectedEvent += p => {
    if (mode == "reject")
        throw new Exception("unexpected accept");
    if (mode == "fixed-mtu") {
        if (p.Mtu != 1024 || !net.ActivateChannelThree(p)) throw new Exception("bounded peer MTU");
        Console.WriteLine($"fixed peer MTU={p.Mtu}");
    }
    remote = p;
    if (mode == "state" && server) {
        if (p.ConnectionState != ConnectionState.Connected) throw new Exception("state setup");
        p.Send(new byte[]{77}, 0, DeliveryMethod.ReliableOrdered);
        long until = timer.ElapsedMilliseconds + 2000;
        while (p.ConnectionState == ConnectionState.Connected && timer.ElapsedMilliseconds < until)
            Thread.Sleep(1);
        if (p.ConnectionState != ConnectionState.Disconnected) throw new Exception("remote state before poll");
        Console.WriteLine("pre-poll state=Disconnected");
    }
    connects++;
    if ((mode == "limit" || mode == "loss") && !net.ActivateChannelThree(p))
        throw new Exception("activate");
};
listener.NetworkReceiveEvent += (p, r, ch, method) => {
    byte[] data = r.GetRemainingBytes();
    if (mode == "state") {
        if (server || !data.SequenceEqual(new byte[]{77})) throw new Exception("state signal");
        disconnecting = true;
        p.Disconnect();
        return;
    }
    if(mode=="wrap") {
        int value=BinaryPrimitives.ReadInt32LittleEndian(data);
        if(data.Length!=4 || value<0 || value>=wrapTotal) throw new Exception("wrap value");
        if(method==DeliveryMethod.ReliableUnordered && ch==2 && !wrapSeen[value]) {wrapSeen[value]=true;wrapReceived++;}
        else if(method==DeliveryMethod.ReliableSequenced && ch==1 && value>wrapLatest) {wrapLatest=value;wrapLatestCount++;}
        else throw new Exception("wrap method, duplicate or sequence");
        bool omit = method == DeliveryMethod.ReliableSequenced && value == 30783;
        if (server && !omit) p.Send(data,ch,method);
        return;
    }
    if (mode == "limit") {
        Console.Error.WriteLine("over-limit delivery");
        Environment.Exit(9);
    }
    if (mode == "migration") {
        if (server) {
            if (migrated)
                p.Send(new byte[] { 1 }, 0, DeliveryMethod.Unreliable);
        } else {
            if (!data.SequenceEqual(new byte[] { 1 }))
                throw new Exception("migration echo");
            finished = true;
            disconnecting = true;
            p.Disconnect();
        }
        return;
    }
    if (server) {
        p.Send(data, ch, method);
        return;
    }
    if (method == DeliveryMethod.ReliableUnordered) {
        if (data.Length == 0 || data[0] >= 40 || ch != 2 || !data.SequenceEqual(Message(data[0])) ||
            !unordered.Add(data[0]))
            throw new Exception("unordered echo");
        return;
    }
    if (method == DeliveryMethod.ReliableSequenced) {
        if (data.Length != 1 || data[0] <= latest || data[0] >= 40 || ch != 1)
            throw new Exception("latest echo");
        latest = data[0];
        return;
    }
    if (method == DeliveryMethod.Unreliable) {
        unreliable = ch == 0 && data.SequenceEqual(new byte[] { 91 });
        return;
    }
    if (method == DeliveryMethod.Sequenced) {
        sequenced = ch == 1 && data.SequenceEqual(new byte[] { 92 });
        return;
    }
    if (method != DeliveryMethod.ReliableOrdered || ch >= 4 ||
        !data.SequenceEqual(Message(expected[ch])))
        throw new Exception("reliable echo mismatch");
    expected[ch] += 4;
    received++;
};
listener.PeerDisconnectedEvent += (p, info) => {
    Console.WriteLine(info.Reason);
    if (mode == "simultaneous" && remote == null)
        return;
    if (mode == "reconnect" && connects < 2)
        return;
    if (mode == "limit") {
        finished = server ? info.Reason == DisconnectReason.InvalidProtocol : true;
        return;
    }
    if (mode == "reject")
        finished = server || info.Reason == DisconnectReason.ConnectionRejected;
    else if (mode == "timeout")
        finished = server && info.Reason == DisconnectReason.Timeout;
    else
        finished = server ? info.Reason == DisconnectReason.RemoteConnectionClose : disconnecting;
};
if (!net.Start(server ? port : mode == "simultaneous" ? port + 1 : 0))
    throw new Exception("bind");
int target = port + (server && mode == "simultaneous" ? 1 : !server && (mode == "migration" || ((mode == "loss" || mode == "wrap") && Environment.GetEnvironmentVariable("LNL_IMPAIRMENT_SEED") != null)) ? 2 : 0);
if (!server || mode == "simultaneous")
    net.Connect("127.0.0.1", target, mode == "reject" ? "incorrect" : "interop");
while (timer.ElapsedMilliseconds < 65000 && !finished) {
    net.PollEvents();
    if (server && mode == "reject" && timer.ElapsedMilliseconds > 4000)
        break;
    if (!server && remote != null && !disconnecting && mode != "state") {
        if (mode == "timeout")
            Environment.Exit(0);
        if (mode == "fixed-mtu" || mode == "stop" || mode == "simultaneous" || mode == "reconnect") {
            if (net.Connect("127.0.0.1", target, "interop") != remote)
                throw new Exception("repeat connect");
            if (mode == "reconnect" && connects == 1) {
                var previous = remote;
                previous.Disconnect();
                remote = null;
                var fresh = net.Connect("127.0.0.1", target, "interop");
                if (fresh == null || fresh == previous)
                    throw new Exception("reconnect");
            } else {
                net.Stop();
                finished = true;
            }
        } else if(mode=="wrap") {
            if(sent<wrapTotal && wrapReceived==sent && timer.ElapsedMilliseconds>=next) {
                for(int n=0;n<64 && sent<wrapTotal;n++,sent++) {
                    var bytes=BitConverter.GetBytes(sent);remote.Send(bytes,2,DeliveryMethod.ReliableUnordered);remote.Send(bytes,1,DeliveryMethod.ReliableSequenced);
                }
                if(sent==32704) next=timer.ElapsedMilliseconds+750;
                net.TriggerUpdate();
            }
            if(wrapReceived==wrapTotal && wrapLatest==wrapTotal-1) {disconnecting=true;remote.Disconnect();}
        } else if (mode == "limit") {
            if (sent == 0 && timer.ElapsedMilliseconds > 500) {
                remote.Send(new byte[61000], 3, DeliveryMethod.ReliableOrdered);
                sent++;
            }
        } else if (mode == "migration") {
            if (timer.ElapsedMilliseconds >= next) {
                remote.Send(new byte[] { 1 }, 0, DeliveryMethod.Unreliable);
                next = timer.ElapsedMilliseconds + 100;
            }
        } else {
            if (sent < 220 && timer.ElapsedMilliseconds >= next) {
                remote.Send(Message(sent), (byte)(sent % 4), DeliveryMethod.ReliableOrdered);
                if (sent < 40) {
                    remote.Send(Message(sent), 2, DeliveryMethod.ReliableUnordered);
                    remote.Send(new byte[] { (byte)sent }, 1, DeliveryMethod.ReliableSequenced);
                }
                sent++;
                int cadence = Environment.GetEnvironmentVariable("LNL_IMPAIRMENT_SEED") != null ? 10 : 100;
                next = timer.ElapsedMilliseconds + (sent == 100 ? 750 : cadence);
            }
            if (!unreliable)
                remote.Send(new byte[] { 91 }, 0, DeliveryMethod.Unreliable);
            if (!sequenced)
                remote.Send(new byte[] { 92 }, 1, DeliveryMethod.Sequenced);
            if (received == 220 && unreliable && sequenced && unordered.Count == 40 && latest == 39) {
                disconnecting = true;
                remote.Disconnect();
            }
        }
    }
    Thread.Sleep(5);
}
if (disconnecting)
    Thread.Sleep(1500);
net.Stop();
if(mode=="wrap") {
    Console.WriteLine($"unordered={wrapReceived} latest={wrapLatest} latest_received={wrapLatestCount}");
    finished=finished && wrapReceived==wrapTotal && wrapLatestCount>32768 && wrapLatest==39999;
}
if (!finished && !(server && mode == "reject"))
    throw new Exception("deadline");
Console.WriteLine($"PASS {args[0]} {mode} received={received}");
if (mode == "loss" && !server)
    Console.WriteLine($"unordered={unordered.Count} latest={latest}");
static byte[] Message(int n) {
    var data = new byte[n == 7 ? 50000 : 32];
    for (int i = 4; i < data.Length; i++)
        data[i] = (byte)(n + i);
    BinaryPrimitives.WriteInt32LittleEndian(data, n);
    return data;
}
sealed class Policy : IChannelThreeFragmentPolicy {
    sealed class Reservation : IChannelThreeFragmentReservation,
                               IChannelThreeReorderWindowReservation {}
    public bool CanReceive(NetPeer p, DeliveryMethod m) => m == DeliveryMethod.ReliableOrdered;
    public IChannelThreeReorderWindowReservation
    TryReserveReorderWindow(NetPeer p) => new Reservation();
    public IChannelThreeFragmentReservation TryBegin(NetPeer p, ushort id, ushort total, byte[] data,
                                                     int off, int len) => total <= 128
                                                                              ? new Reservation()
                                                                              : null;
    public bool TryRetain(IChannelThreeFragmentReservation r, ushort part, int len) => true;
    public bool TryAllocateCompleted(IChannelThreeFragmentReservation r, int len) => len <= 60000;
    public bool IsExpired(IChannelThreeFragmentReservation r) => false;
    public void Release(IChannelThreeFragmentReservation r, ChannelThreeFragmentReleaseReason why) {}
    public void ReleaseReorderWindow(IChannelThreeReorderWindowReservation r,
                                     ChannelThreeFragmentReleaseReason why) {}
}
