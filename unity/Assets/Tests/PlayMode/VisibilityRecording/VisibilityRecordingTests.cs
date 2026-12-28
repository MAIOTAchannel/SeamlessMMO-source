#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Entity;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public class VisibilityRecordingTests
{
    const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;
    const string Session = "visibility-recorder";
    const int Player = 730001, Npc = 730002;
    static readonly Vector3 Origin = new(1024, 256, 1024);

    static object Call(object obj, string name, params object[] args) =>
        obj.GetType().GetMethod(name, Flags).Invoke(obj, args);
    static T Field<T>(object obj, string name) =>
        (T)obj.GetType().GetField(name, Flags).GetValue(obj);

    [UnityTest]
    public IEnumerator Record()
    {
        string output = Environment.GetEnvironmentVariable("ZONE_VISIBILITY_RECORD");
        if (string.IsNullOrWhiteSpace(output)) Assert.Ignore("Set ZONE_VISIBILITY_RECORD to the output JSON file.");
        Assert.IsNull(NetworkEntityManager.GetEntity(Player));
        Assert.IsNull(NetworkEntityManager.GetEntity(Npc));
        var host = new GameObject("Visibility recorder host");
        host.SetActive(false); // Install isolated packet endpoints without starting the production services.
        var boundaryObject = new GameObject("Visibility recorder boundary");
        boundaryObject.SetActive(false);
        var player = new GameObject("Visibility recorder player");
        var npc = new GameObject("Visibility recorder npc");
        var listener = new EventBasedNetListener();
        var receiver = new EventBasedNetListener();
        var sender = new NetManager(listener) { ChannelsCount = 3 };
        var client = new NetManager(receiver) { ChannelsCount = 3 };
        var oldServer = Server.Instance;
        var messages = new JArray();
        var frames = new JArray();
        var multiFrames = new JArray();
        var phases = new JArray();
        var snapshots = new JArray();
        var membership = new JArray();
        var extras = new Dictionary<int,GameObject>();
        int receivePhase = -1;
        var phaseNames = new List<string>();
        bool[] fence = new bool[2];
        NetPeer peer = null;
        listener.ConnectionRequestEvent += req => req.AcceptIfKey(Session);
        listener.PeerConnectedEvent += connected => peer = connected;
        receiver.NetworkReceiveEvent += (_, data, channel, method) =>
        {
            byte[] bytes = data.GetRemainingBytes();
            if (bytes.Length == 1 && bytes[0] == 255) fence[channel] = true;
            else if (channel == 1 && bytes.Length == 1) {
                receivePhase = bytes[0];
                Assert.AreEqual(phases.Count,receivePhase);
                phases.Add(new JObject { ["name"]=phaseNames[receivePhase], ["packets"]=new JArray() });
            } else {
                var row = new JObject { ["channel"]=channel, ["method"]=(int)method,
                    ["hex"]=BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant() };
                if (channel == 2) snapshots.Add(row);
                else if (channel == 1 && receivePhase >= 0)
                    ((JArray)phases[receivePhase]["packets"]).Add(row);
                else messages.Add(row);
            }
        };
        try
        {
            Assert.IsTrue(sender.Start());
            Assert.IsTrue(client.Start());
            client.Connect("127.0.0.1", sender.LocalPort, Session);
            float until = Time.realtimeSinceStartup + 10f;
            while (peer == null) {
                sender.PollEvents(); client.PollEvents();
                Assert.Less(Time.realtimeSinceStartup, until, "loopback connect");
                yield return null;
            }
            var server = host.AddComponent<Server>();
            var gateway = host.AddComponent<GatewayConnector>();
            var queue = host.AddComponent<NetworkSendQueue>();
            typeof(NetworkManagerBase).GetField("processor", Flags).SetValue(server, new NetPacketProcessor());
            typeof(NetworkManagerBase).GetField("writer", Flags).SetValue(server, new NetDataWriter());
            Server.Instance = server;
            Field<List<NetPeer>>(server,"peers").Add(peer);
            typeof(GatewayConnector).GetField("_server",Flags).SetValue(gateway,server);
            Field<Dictionary<string,NetPeer>>(gateway,"_sessionGateways")[Session] = peer;
            Field<Dictionary<string,int>>(gateway,"_sessionEntities")[Session] = Player;
            Field<Dictionary<int,string>>(gateway,"_entitySessions")[Player] = Session;
            player.transform.position = Origin;
            npc.transform.position = Origin + Vector3.up * 4;
            NetworkEntityManager.RegisterEntity(Player, player);
            NetworkEntityManager.RegisterEntity(Npc, npc);
            gateway.SendTargetedPacket(Session, new SpawnEntityPacket { EntityId=Player, EntityType="Entity/Player",
                X=Origin.x, Y=Origin.y, Z=Origin.z, IsOwner=true });
            Call(gateway,"OnPlayerInterestSettings",new PlayerInterestSettingsPacket {
                EntityId=Player, VisibilityDistance=50, MaxOtherPlayers=30 });
            gateway.RegisterNpcEntity(Npc,"Entity/Enemy");
            Call(gateway,"RefreshAllInterests");
            Call(gateway,"RefreshAllInterests"); // Still stationary; no second spawn.
            gateway.UnregisterNpcEntity(Npc);
            var colliders = new List<Collider>();
            for (int i=0;i<2;i++) {
                var child = new GameObject("fixture-" + i);
                child.transform.SetParent(player.transform,false);
                child.transform.localPosition = Vector3.forward * (.125f * i);
                child.AddComponent<SphereCollider>().radius = .125f;
                colliders.Add(child.GetComponent<Collider>());
            }
            boundaryObject.transform.position = Origin;
            var box = boundaryObject.AddComponent<BoxCollider>();
            box.isTrigger = true;
            var boundary = boundaryObject.AddComponent<ZoneBoundaryTrigger>();
            typeof(ZoneBoundaryTrigger).GetField("gatewayConnecter",Flags).SetValue(boundary,gateway);
            typeof(ZoneBoundaryTrigger).GetField("triggerBoxCollider",Flags).SetValue(boundary,box);
            typeof(ZoneBoundaryTrigger).GetField("targetZoneName",Flags).SetValue(boundary,"other");
            foreach (float x in new[] { 0f,0f,-2f,0f,2f }) {
                player.transform.position = Origin + Vector3.right * x;
                Physics.SyncTransforms();
                var hits = new Collider[32];
                int count = Physics.OverlapBoxNonAlloc(Origin,Vector3.one*.5f,hits,Quaternion.identity,~0,QueryTriggerInteraction.Ignore);
                var ids = hits.Take(count).Select(c => colliders.IndexOf(c)+1).ToArray();
                Assert.IsFalse(ids.Contains(0),"Unexpected scene collider in fixture");
                frames.Add(new JObject { ["x"]=x, ["hits"]=new JArray(ids) });
                Call(boundary,"FixedUpdate");
            }
            queue.Broadcast(new DespawnEntityPacket { EntityId=11 });
            queue.SendExcept(peer,new DespawnEntityPacket { EntityId=12 });
            queue.SendTo(peer,new DespawnEntityPacket { EntityId=13 });
            Call(queue,"LateUpdate");
            // Reliable markers delimit same-frame calls at the receiver, including calls emitting zero packets.
            int fixtureFrame = Time.frameCount;
            void Phase(string name) {
                Assert.AreEqual(fixtureFrame,Time.frameCount);
                byte index = checked((byte)phaseNames.Count);
                phaseNames.Add(name);
                peer.Send(new byte[]{index},1,DeliveryMethod.ReliableOrdered);
            }
            GameObject Extra(int id,Vector3 pos) {
                Assert.IsNull(NetworkEntityManager.GetEntity(id));
                var obj = new GameObject("visibility-" + id);
                obj.transform.position = pos;
                NetworkEntityManager.RegisterEntity(id,obj);
                extras.Add(id,obj);
                return obj;
            }
            const int second = Player+2;
            const string otherSession = "second-viewer";
            void SaveMembership(string name) {
                var visible=Field<Dictionary<string,HashSet<int>>>(gateway,"_visibleEntitiesBySession");
                membership.Add(new JObject { ["phase"]=name,
                    ["first"]=new JArray(visible[Session].OrderBy(id=>id)),
                    ["second"]=new JArray(visible[otherSession].OrderBy(id=>id)) });
            }
            var secondPlayer = Extra(second,Origin+Vector3.right*2);
            colliders.Add(secondPlayer.AddComponent<SphereCollider>());
            ((SphereCollider)colliders[2]).radius=.125f;
            Field<Dictionary<string,NetPeer>>(gateway,"_sessionGateways")[otherSession]=peer;
            Field<Dictionary<string,int>>(gateway,"_sessionEntities")[otherSession]=second;
            Field<Dictionary<int,string>>(gateway,"_entitySessions")[second]=otherSession;
            foreach (var xs in new[]{new[]{0,0},new[]{-2,2},new[]{0,0},new[]{2,-2}}) {
                Phase("boundary-"+multiFrames.Count);
                player.transform.position=Origin+Vector3.right*xs[0];
                secondPlayer.transform.position=Origin+Vector3.right*xs[1];
                Physics.SyncTransforms();
                var hits=new Collider[32];
                int count=Physics.OverlapBoxNonAlloc(Origin,Vector3.one*.5f,hits,Quaternion.identity,~0,QueryTriggerInteraction.Ignore);
                var ids=hits.Take(count).Select(c=>colliders.IndexOf(c)+1).ToArray();
                Assert.IsFalse(ids.Contains(0));
                multiFrames.Add(new JObject { ["x"]=new JArray(xs),["hits"]=new JArray(ids) });
                Call(boundary,"FixedUpdate");
            }
            // Supply settings to the second session while both players are stationary.
            Phase("viewer-join"); Call(gateway,"RefreshAllInterests");
            Phase("viewer-settings");
            Call(gateway,"OnPlayerInterestSettings",new PlayerInterestSettingsPacket {
                EntityId=second,VisibilityDistance=50,MaxOtherPlayers=30 });
            SaveMembership("viewer-settings");
            Phase("npc-slot-reuse");
            foreach (int offset in new[]{10,11,12,13}) {
                int id=Player+offset;
                Extra(id,Origin+Vector3.up*4);
                if (offset==13) gateway.UnregisterNpcEntity(Player+11);
                gateway.RegisterNpcEntity(id,"Entity/Enemy");
            }
            Call(gateway,"RefreshAllInterests");
            SaveMembership("npc-slot-reuse");
            Phase("idle"); Call(gateway,"RefreshAllInterests");
            SaveMembership("idle");
            Phase("viewer-exit");
            secondPlayer.transform.position=Origin+Vector3.right*100;
            Call(gateway,"RefreshAllInterests");
            SaveMembership("viewer-exit");
            Phase("npc-late");
            var director=host.AddComponent<NpcDirector>();
            typeof(NpcDirector).GetField("_gatewayConnector",Flags).SetValue(director,gateway);
            director.RegisterManagedMovement(Player+13,extras[Player+13]);
            Call(director,"LateUpdate");
            Phase("ghost-spawn");
            var ghosts=host.AddComponent<GhostEntitySystem>();
            typeof(GhostEntitySystem).GetField("_connector",Flags).SetValue(ghosts,gateway);
            var records=Field<System.Collections.IDictionary>(ghosts,"_ghosts");
            var recordType=typeof(GhostEntitySystem).GetNestedType("GhostRecord",BindingFlags.NonPublic);
            // Seed already-instantiated display objects, then call the production expiry and despawn paths.
            foreach (int offset in new[]{22,20,21}) {
                int id=Player+offset;
                var obj=Extra(id,Origin+Vector3.up);
                var record=Activator.CreateInstance(recordType,true);
                recordType.GetField("Object").SetValue(record,obj);
                recordType.GetField("LastUpdateTime").SetValue(record,Time.unscaledTime-(offset==20?2f:4f));
                records.Add(id,record);
                gateway.RegisterGhostEntity(id,"Entity/Enemy");
            }
            Call(gateway,"RefreshAllInterests");
            Phase("ghost-expiry"); Call(ghosts,"SweepTimedOutGhosts");
            SaveMembership("ghost-expiry");
            Assert.AreEqual(1,records.Count);
            Assert.IsTrue(records.Contains(Player+20));
            var router=host.AddComponent<StarterTownZoneRouter>();
            typeof(StarterTownZoneRouter).GetField("_gateway",Flags).SetValue(router,gateway);
            typeof(StarterTownZoneRouter).GetField("logicalZoneName",Flags).SetValue(router,"StarterTown");
            Phase("west-east-south");
            Call(router,"Route",Session,new Vector3(-254,0,0),Vector3.left);
            Call(router,"Route",Session,new Vector3(-11,0,0),Vector3.right);
            Call(router,"Route",Session,new Vector3(-100,0,-99),Vector3.back);
            Call(router,"Route",Session,new Vector3(-100,0,-102),Vector3.back);
            for (byte channel=0;channel<2;channel++) peer.Send(new byte[]{255},channel,DeliveryMethod.ReliableOrdered);
            until = Time.realtimeSinceStartup+10f;
            while (!fence.All(x=>x) || snapshots.Count==0) {
                sender.PollEvents(); client.PollEvents();
                Assert.Less(Time.realtimeSinceStartup, until, "loopback ordered channel fences");
                yield return null;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
            File.WriteAllText(output,new JObject { ["version"]=2, ["frames"]=frames, ["messages"]=messages,
                ["multiFrames"]=multiFrames, ["phases"]=phases, ["snapshots"]=snapshots, ["membership"]=membership }.ToString());
            Assert.AreEqual(9,messages.Count,"Expected 7 control and 2 gameplay packets. Capture saved to " + output);
            Assert.AreEqual(phaseNames.Count,phases.Count);
            Assert.AreEqual(1,snapshots.Count);
        }
        finally
        {
            Server.Instance = oldServer;
            client.Stop(); sender.Stop();
            foreach (var entry in extras) {
                if (NetworkEntityManager.GetEntity(entry.Key)==entry.Value && entry.Value)
                    NetworkEntityManager.RemoveEntity(entry.Key,false);
            }
            if (NetworkEntityManager.GetEntity(Player) == player) NetworkEntityManager.RemoveEntity(Player,false);
            if (NetworkEntityManager.GetEntity(Npc) == npc) NetworkEntityManager.RemoveEntity(Npc,false);
            if (player) Object.DestroyImmediate(player);
            if (npc) Object.DestroyImmediate(npc);
            Object.DestroyImmediate(boundaryObject); Object.DestroyImmediate(host);
        }
    }
}
#endif
