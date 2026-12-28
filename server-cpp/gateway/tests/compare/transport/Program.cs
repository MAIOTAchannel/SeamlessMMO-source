using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Zone;

// Run the Remote Gateway receive methods over a loopback peer with a pending binding.
// Install the in-memory session directory used by the real vitals handler.
var gateway = Assembly.Load("GatewayServer").GetType("GatewayServer.GateWayServer", true)!;
const BindingFlags members = BindingFlags.NonPublic | BindingFlags.Static;
MethodInfo Handler(string name) => gateway.GetMethod(name, members)!;
Environment.SetEnvironmentVariable("GATEWAY_UDP_PORT", "+9123");
Console.WriteLine($"Gateway UDP port={gateway.GetField("Port", members)!.GetValue(null)}");
var processor = (NetPacketProcessor)gateway.GetField("ControlProcessor", members)!.GetValue(null)!;
var listener = new EventBasedNetListener();
listener.ConnectionRequestEvent += request => request.AcceptIfKey("reference");
var server = new NetManager(listener) { ChannelsCount = 4 };
var clientListener = new EventBasedNetListener();
var client = new NetManager(clientListener) { ChannelsCount = 4 };
var responses = new NetPacketProcessor();
int replies = 0;
responses.SubscribeReusable<AdventureOperationPermitPacket>(p => { if (p.SessionId == "player" && !p.IsAdventureMode) replies++; });
clientListener.NetworkReceiveEvent += (_, reader, _, _) => { responses.ReadAllPackets(reader); reader.Recycle(); };
if (!server.Start(0) || !client.Start(0)) throw new IOException("Cannot bind loopback");
client.Connect("127.0.0.1", server.LocalPort, "reference");
void Pump(Func<bool> done) {
    var limit = System.Diagnostics.Stopwatch.StartNew();
    while (!done() && limit.Elapsed < TimeSpan.FromSeconds(5)) {
        server.PollEvents(); client.PollEvents(); Thread.Sleep(1);
    }
    if (!done()) throw new TimeoutException();
}
Pump(() => server.ConnectedPeersCount == 1 && client.ConnectedPeersCount == 1);
var source = server.FirstPeer;
var sessions = (IDictionary)gateway.GetField("SessionsByClient", members)!.GetValue(null)!;
var sessionType = gateway.Assembly.GetType("GatewayServer.GatewaySession", true)!;
var session = Activator.CreateInstance(sessionType)!;
void Set(string field, object value) => sessionType.GetProperty(field)!.SetValue(session, value);
Set("SessionId","player"); Set("ClientPeer",source); sessions.Add(source, session);
var zonePeer = client.FirstPeer;
Set("ZonePeer", zonePeer);
var snapshotProperty = sessionType.GetProperty("RemoteProgressSnapshot")!;
var snapshot = Activator.CreateInstance(snapshotProperty.PropertyType)!;
var statusProperty = snapshot.GetType().GetProperty("Status")!;
var status = Activator.CreateInstance(statusProperty.PropertyType)!;
status.GetType().GetProperty("Level")!.SetValue(status, 1);
statusProperty.SetValue(snapshot, status);
snapshotProperty.SetValue(session, snapshot);
var directoryType = gateway.Assembly.GetType("GatewayServer.InMemorySessionDirectory", true)!;
var directory = Activator.CreateInstance(directoryType)!;
directoryType.GetMethod("Register")!.Invoke(directory, [session]);
// These handlers read only Sessions and ProgressMode from the process composition.
var compositionField = gateway.GetField("_composition", members)!;
var composition = RuntimeHelpers.GetUninitializedObject(compositionField.FieldType);
compositionField.FieldType.GetField("<Sessions>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(composition, directory);
compositionField.SetValue(null, composition);
var securityField = gateway.GetField("_security", members)!;
var security = RuntimeHelpers.GetUninitializedObject(securityField.FieldType);
var mode = securityField.FieldType.GetField("<ProgressMode>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
mode.SetValue(security, Enum.Parse(mode.FieldType, "Remote"));
securityField.SetValue(null, security);
var ack = new ZoneBindingAcknowledgedPacket { ZoneId = 1, BootLifecycleId = "boot", BindingNonce = "nonce" };
var vitals = new PlayerVitalsReportPacket { SessionId = "player", CurrentHealth = 37 };
int accepted = 0;
Action<PlayerVitalsReportPacket, NetPeer> recordVitals = (packet, peer) => {
    if (packet.CurrentHealth != 37) throw new InvalidDataException();
    accepted++;
    Handler("OnPlayerVitalsReport").Invoke(null, [packet, peer]);
};
Handler("SubscribeControl").MakeGenericMethod(typeof(PlayerVitalsReportPacket)).Invoke(null, [recordVitals]);
var metrics = gateway.Assembly.GetType("GatewayServer.GatewayMetrics", true)!;
var controlCount = (Prometheus.Counter)metrics.GetField("ControlPackets", members)!.GetValue(null)!;
foreach (var (scenario, method, startsWithAck, hasVitals) in new[] {
    ("control-ack", "HandleControlPackets", true, false),
    ("control-ack-vitals", "HandleControlPackets", true, true),
    ("control-vitals", "HandleControlPackets", false, true),
    ("movement-vitals", "HandleMovementSnapshotPackets", false, true) })
{
    Set("IsAwaitingZoneBindingAcknowledgement",true); Set("PendingZoneBindingZoneId",1);
    Set("PendingZoneBindingBootLifecycleId","boot"); Set("PendingZoneBindingNonce","nonce");
    Set("RemoteCurrentHealth", 100);
    var before = replies;
    var writer = new NetDataWriter();
    if (startsWithAck) processor.Write(writer, ack);
    if (hasVitals) processor.Write(writer, vitals);
    var reader = new NetDataReader(writer.CopyData());
    var handler = Handler(method);
    var socket = Enum.Parse(handler.GetParameters()[2].ParameterType, startsWithAck ? "Client" : "Zone");
    accepted = 0;
    var count = controlCount.WithLabels(nameof(PlayerVitalsReportPacket), "in", startsWithAck ? "client" : "zone");
    var previous = count.Value;
    handler.Invoke(null, [startsWithAck ? source : zonePeer, reader, socket]);
    if (startsWithAck) Pump(() => replies > before);
    Console.WriteLine($"{scenario} accepted={accepted} remaining={reader.AvailableBytes} replies={replies-before} dispatch={count.Value-previous} hp={sessionType.GetProperty("RemoteCurrentHealth")!.GetValue(session)}");
}
client.Stop(); server.Stop();
foreach (var raw in new[] { "+9123", " \t+9123\r", "-0", "1,234", "+-1", "\u00a09123\u00a0", "2147483648" })
    Console.WriteLine($"{System.Text.Json.JsonSerializer.Serialize(raw)} port={(int.TryParse(raw,out var value) ? value : 9050)} strict={int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out _)}");
