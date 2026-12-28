using System.Diagnostics;
using System.Net;
using LiteNetLib;

const int port = 29660;
string dir = args[1];
int target = int.Parse(args[2]);
if (target < 1 || target > 9999) return 2;
var clock = Stopwatch.StartNew();
int established = 0, closed = 0;
int current = 0, peak = 0, minimum = target;
long next = 0;
if (args[0] == "server") {
    var listener = new EventBasedNetListener();
    var server = new NetManager(listener) { IPv6Enabled = false, ChannelsCount = 3 };
    listener.ConnectionRequestEvent += r => r.AcceptIfKey("scale");
    listener.PeerConnectedEvent += p => {established++;current++;peak=Math.Max(peak,current);};
    listener.PeerDisconnectedEvent += (p,i) => {closed++;current--;};
    if (!server.Start(IPAddress.Loopback,IPAddress.IPv6Loopback,port)) return 2;
    File.WriteAllText(Path.Combine(dir,"ready"),"1");
    while (clock.Elapsed.TotalSeconds < 380) {
        server.PollEvents();
        if(File.Exists(Path.Combine(dir,"hold"))) minimum=Math.Min(minimum,current);
        if(clock.ElapsedMilliseconds>=next) {
            Console.WriteLine($"ms={clock.ElapsedMilliseconds} active={current} total={established} closed={closed}");
            next+=1000;
        }
        if(File.Exists(Path.Combine(dir,"done"))) break;
        Thread.Sleep(2);
    }
    Console.WriteLine($"SUMMARY server=cs target={target} active={current} peak={peak} hold_min={minimum} closed={closed}");
    File.WriteAllText(Path.Combine(dir,"udp-before-server-stop"), File.ReadAllText("/proc/net/snmp"));
    File.WriteAllText(Path.Combine(dir,"sockets-before-server-stop"), File.ReadAllText("/proc/net/udp"));
    server.Stop();
    File.WriteAllText(Path.Combine(dir,"udp-after-server-stop"), File.ReadAllText("/proc/net/snmp"));
    return established==target && current==target && minimum==target && closed==0 ? 0 : 4;
}
var clients = new List<NetManager>(target);
var peers = new HashSet<NetPeer>(ReferenceEqualityComparer.Instance);
long previous=0, hold=-1;
while(clock.Elapsed.TotalSeconds<375) {
    for(int i=0;i<4 && clients.Count<target;i++) {
        var listener=new EventBasedNetListener();
        listener.PeerConnectedEvent+=p=>{established++;peers.Add(p);};
        listener.PeerDisconnectedEvent+=(p,info)=>{closed++;peers.Remove(p);};
        var client=new NetManager(listener){IPv6Enabled=false,ReconnectDelay=1000};
        if(!client.StartInManualMode(IPAddress.Loopback,IPAddress.IPv6Loopback,0)) return 3;
        client.Connect("127.0.0.1",port,"scale");clients.Add(client);
    }
    long now=clock.ElapsedMilliseconds;
    foreach(var client in clients) {client.PollEvents();client.ManualUpdate(now-previous);}
    previous=now;current=peers.Count;peak=Math.Max(peak,current);
    if(hold<0 && (current==target || now>=180000)) {
        hold=now;File.WriteAllText(Path.Combine(dir,"udp-hold"), File.ReadAllText("/proc/net/snmp"));File.WriteAllText(Path.Combine(dir,"hold"),"1");
    }
    if(hold>=0) minimum=Math.Min(minimum,current);
    if(now>=next){Console.WriteLine($"ms={now} started={clients.Count} total={established} active={current} closed={closed}");next+=1000;}
    if(hold>=0 && now-hold>=180000) break;
    Thread.Sleep(15);
}
Console.WriteLine($"SUMMARY client target={target} started={clients.Count} total={established} active={current} peak={peak} hold_min={minimum} hold_ms={clock.ElapsedMilliseconds-hold} closed={closed}");
bool heldForThreeMinutes=hold>=0 && clock.ElapsedMilliseconds-hold>=180000;
File.WriteAllText(Path.Combine(dir,"done"),"1");
Thread.Sleep(1100);
foreach(var client in clients) client.Stop(false);
return clients.Count==target && established==target && minimum==target && current==target && closed==0 && heldForThreeMinutes ? 0 : 4;
