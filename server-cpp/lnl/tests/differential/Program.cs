using LiteNetLib;
using System.Net;
using System.Reflection;
using System.Buffers.Binary;

var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
var manager = new LiteNetManager(null) { MtuDiscovery = true };
var ep = new IPEndPoint(IPAddress.Loopback, 27010);
var peerType = typeof(LiteNetPeer);
var constructor = peerType.GetConstructor(flags,null,new[]{typeof(LiteNetManager),typeof(IPEndPoint),typeof(int)},null)!;
var packetType = peerType.Assembly.GetType("LiteNetLib.NetPacket")!;
var makePacket = packetType.GetConstructor(flags,null,new[]{typeof(int)},null)!;
var data = packetType.GetField("RawData",flags)!;
var initiate = peerType.GetMethod("InitiateEndPointChange",flags)!;
var finish = peerType.GetMethod("FinishEndPointChange",flags)!;
var processMtu = peerType.GetMethod("ProcessMtuPacket",flags)!;
var processDisconnect = peerType.GetMethod("ProcessDisconnect",flags)!;
int[] sizes = {1164,1392,1404,1424,1432};
string trace;
while ((trace=Console.ReadLine()) != null) {
    var peer = (LiteNetPeer)constructor.Invoke(new object[]{manager,ep,1});
    var snapshots = new List<string>();
    foreach(char op in trace) {
        int result=0;
        switch(op) {
        case 'a': initiate.Invoke(peer,null); break;
        case 'b': finish.Invoke(peer,new object[]{ep}); break;
        case 'c': case 'd': case 'e': case 'f': case 'g':
            int size=sizes[op-'c'];
            var packet=makePacket.Invoke(new object[]{size});
            var bytes=(byte[])data.GetValue(packet)!;
            bytes[0]=11;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1),size);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(size-4),size);
            processMtu.Invoke(peer,new[]{packet});
            break;
        case 'h':
            var disc=makePacket.Invoke(new object[]{9});
            ((byte[])data.GetValue(disc)!)[0]=8;
            result=Convert.ToInt32(processDisconnect.Invoke(peer,new[]{disc}));
            break;
        default: throw new ArgumentException("Unknown operation");
        }
        snapshots.Add($"{(int)peer.ConnectionState}:{peer.Mtu}:{result}");
    }
    Console.WriteLine(string.Join(" ",snapshots));
}
