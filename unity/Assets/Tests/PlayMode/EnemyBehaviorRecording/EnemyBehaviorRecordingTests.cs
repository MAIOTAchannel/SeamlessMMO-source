#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Behavior;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public class EnemyBehaviorRecordingTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static FieldInfo Field(Type t, string name) {
        while (t != null) {
            var f = t.GetField(name, Flags | BindingFlags.DeclaredOnly);
            if (f != null) return f;
            t = t.BaseType;
        }
        throw new MissingFieldException(name);
    }
    private static void Set(object o,string name,object v) => Field(o.GetType(),name).SetValue(o,v);
    private static T Read<T>(object o,string name) => (T)Field(o.GetType(),name).GetValue(o);
    private static JArray V(Vector3 v) => new JArray(v.x,v.y,v.z);
    [UnityTest]
    public IEnumerator Record() {
        string output=Environment.GetEnvironmentVariable("ZONE_BEHAVIOR_OUTPUT");
        if (string.IsNullOrWhiteSpace(output)) Assert.Ignore("Set ZONE_BEHAVIOR_OUTPUT to capture");
        Directory.CreateDirectory(output);
        foreach (string file in new[]{"Enemy01_Slime","Enemy02_Archer","Enemy03_Guardian","EnemyDefault","EnemyTrailGuardian"})
            foreach (string scenario in new[]{"route","interrupt-chase","interrupt-attack","interrupt-return"})
                yield return Capture(output,file,scenario);
    }
    private static IEnumerator Capture(string output,string file,string scenario) {
        string path=Path.Combine(output,file+"-"+scenario+".json");
        Assert.False(File.Exists(path),"Use a fresh recording directory");
        var source=AssetDatabase.LoadAssetAtPath<EnemyDefinition>("Assets/_Shared/Enemy/Definitions/"+file+".asset");
        Assert.NotNull(source);
        var definition=Object.Instantiate(source);
        var services=new GameObject("Recording services");
        services.SetActive(false);
        var player=new GameObject("Recording player");
        var owner=new GameObject("Recording enemy");
        var ground=GameObject.CreatePrimitive(PrimitiveType.Cube);
        const int playerId=810001, enemyId=810002;
        Assert.IsNull(NetworkEntityManager.GetEntity(playerId));
        Assert.IsNull(NetworkEntityManager.GetEntity(enemyId));
        var arrowAsset=AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Arrow.prefab");
        var originalLoader=NetworkEntitySpawner.EditorInstantiateOverride;
        var arrows=new List<ProjectileMovement>();
        var previous=Server.Instance;
        var oldDelta=Time.captureDeltaTime;
        var randomState=UnityEngine.Random.state;
        try {
            Time.captureDeltaTime=.05f;
            var server=services.AddComponent<Server>();
            Server.Instance=server;
            Set(server,"processor",new NetPacketProcessor());
            var connector=services.AddComponent<GatewayConnector>();
            var combat=services.AddComponent<ServerCombatSystem>();
            Set(combat,"_gatewayConnector",connector); Set(connector,"_server",server);
            Read<IDictionary>(connector,"_sessionEntities").Add("capture",playerId);
            Read<IDictionary>(connector,"_viewerSessionsByEntity").Add(enemyId,new HashSet<string>{"capture"});
            Read<IDictionary>(connector,"_sessionGateways").Add("capture",null);
            var packets=new List<byte[]>();
            Read<IDictionary>(connector,"_preReadyAdmissionPayloads").Add("capture",packets);
            var kinds=new Dictionary<ulong,string>();
            void Packet<T>(T instance,string kind) where T:class,new() {
                kinds.Add(BitConverter.ToUInt64(connector.SerializeGameplayPacket(instance),0),kind);
            }
            Packet(new EntityDamagedPacket(),"damaged");
            Packet(new EntityDiedPacket(),"died");
            Packet(new CombatActionAcceptedPacket(),"attack");
            Packet(new GuardianTelegraphStartPacket(),"telegraph");
            Packet(new GuardianTelegraphReleasePacket(),"release");
            Packet(new GuardianTelegraphCancelPacket(),"cancel");
            ground.transform.position=new Vector3(0,-.5f,0);
            ground.transform.localScale=new Vector3(100,1,100);
            Physics.SyncTransforms();
            // Remove the random input from the fixture without changing any project asset.
            Set(definition,"wanderRadius",0f); Set(definition,"minRetargetIntervalSec",3f);
            Set(definition,"maxRetargetIntervalSec",3f);             NetworkEntitySpawner.EditorInstantiateOverride=(key,p,q,parent,track,own)=>{
                Assert.AreEqual("Entity/Arrow",key);
                var spawned=Object.Instantiate(arrowAsset,p,q,parent);
                var projectile=spawned.GetComponent<ProjectileMovement>();
                Assert.NotNull(projectile);
                projectile.enabled=false;
                arrows.Add(projectile);
                return System.Threading.Tasks.Task.FromResult(spawned);
            };
            CombatIdentity.Ensure(player,CombatFaction.Player);
            var victim=EntityHealth.Ensure(player);
            victim.Initialize(10000);
            NetworkEntityManager.RegisterEntity(playerId,player);
            NetworkEntityManager.RegisterEntity(enemyId,owner);
            var agent=owner.AddComponent<BehaviorGraphAgent>(); agent.enabled=false;
            EnemyBase enemy;
            string controller;
            if (file=="EnemyTrailGuardian") { enemy=owner.AddComponent<TrailGuardianEnemy>(); controller="guardian"; }
            else if (definition.AttackKind==EnemyAttackKind.Ranged) { enemy=owner.AddComponent<RangedEnemy>(); controller="ranged"; }
            else { enemy=owner.AddComponent<MeleeEnemy>(); controller="melee"; }
            owner.GetComponent<PlayerMovement>().enabled=false;
            enemy.enabled=false;
            Set(enemy,"_gatewayConnector",connector); Set(enemy,"_combatSystem",combat);
            float configured=Time.time;
            enemy.Configure(definition,null);
            enemy.SuppressGatewayKillReward=true;
            agent.enabled=false;
            var graph=agent.Graph;
            var module=graph.GetType().GetProperty("RootGraph",Flags).GetValue(graph);
            var root=(EnemyReactivePriorityComposite)((Modifier)Read<Node>(module,"Root")).Child;
            var bb=Read<object>(enemy,"_blackboard");
            object B(string name)=>bb.GetType().GetProperty(name,Flags).GetValue(bb);
            var frames=new JArray();
            graph.Start();
            string phase="wander";
            float deadline=Time.unscaledTime+12f;
            var movement=owner.GetComponent<PlayerMovement>();
            bool ranged=controller=="ranged", guardian=controller=="guardian";
            while(true) {
                yield return new WaitForSecondsRealtime(.05f);
                Assert.Less(Time.unscaledTime,deadline,file+"/"+scenario+" timed out at "+phase);
                var before=owner.transform.position;
                float distance=phase=="wander" || phase=="return" || phase=="home" ? 100f :
                    phase=="search" || phase=="chase" ? (definition.DetectionRadius+definition.AttackRange)*.5f : .5f;
                player.transform.position=before+Vector3.forward*distance;
                int oldHp=victim.CurrentHealth, arrowStart=arrows.Count;
                packets.Clear();
                int priorActive=Read<int>(root,"_activeChildIndex");
                bool kill=phase=="kill";
                if(kill) Assert.True(enemy.Health.ApplyDamage(enemy.Health.CurrentHealth,playerId,CombatFaction.Player));
                graph.Tick();
                var notices=new JArray();
                foreach(var packet in packets) {
                    if(kinds.TryGetValue(BitConverter.ToUInt64(packet,0),out string kind)) notices.Add(kind);
                }
                var newArrows=new JArray();
                foreach(var arrow in arrows.Skip(arrowStart)) {
                    Assert.AreEqual(enemyId,arrow.OwnerEntityId);
                    Assert.GreaterOrEqual(NetworkEntityManager.GetEntityId(arrow.gameObject),0);
                    newArrows.Add(new JObject {["owner"]=arrow.OwnerEntityId,["position"]=V(arrow.transform.position),
                        ["velocity"]=V(arrow.Velocity),["damage"]=arrow.Damage});
                }
                Vector2 input=Read<Vector2>(movement,"currentInput");
                Vector3 wish=new Vector3(input.x,0,input.y);
                // Advance only the planar fixture pose. Ground collision and gravity are covered by movement_replay.
                owner.transform.position=before+wish*((float)B("AppliedMoveSpeed")*Time.deltaTime);
                var active=Read<int>(root,"_activeChildIndex");
                frames.Add(new JObject {
                    ["phase"]=phase,["kill"]=kill,["before"]=V(before),["after"]=V(owner.transform.position),
                    ["input"]=V(wish),["arrows"]=newArrows,["victimDamage"]=oldHp-victim.CurrentHealth,
                    ["frame"]=Time.frameCount,["time"]=Time.time,["unscaled"]=Time.unscaledTime,["delta"]=Time.deltaTime,
                    ["player"]=V(player.transform.position),["state"]=(int)enemy.State,["active"]=Read<int>(root,"_activeChildIndex"),
                    ["nodes"]=new JArray(root.Children.Select(node=>(int)node.CurrentStatus)),["target"]=enemy.TargetEntityId,["anchor"]=V((Vector3)B("Anchor")),["wander"]=V((Vector3)B("WanderTarget")),
                    ["search"]=(float)B("NextTargetSearchTime"),["retarget"]=(float)B("NextRetargetTime"),
                    ["ready"]=(float)B("NextAttackReadyTime"),["release"]=(float)B("AttackReleaseTime"),
                    ["speed"]=(float)B("AppliedMoveSpeed"),["windup"]=(bool)B("WindupStarted"),["notifications"]=notices
                });
                string next=phase;
                bool has(string name)=>notices.Values<string>().Contains(name);
                switch(phase) {
                    case "wander": if(active==6) next="search"; break;
                    case "search": if(enemy.TargetEntityId==playerId && enemy.State==EnemyBase.EnemyState.Chase) next="chase"; break;
                    case "chase":
                        if(active==4 && wish.sqrMagnitude>.01f)
                            next=scenario=="interrupt-chase" ? "kill" : "attack";
                        break;
                    case "attack":
                        if(scenario=="interrupt-attack" && has(guardian?"telegraph":"attack")) next="kill";
                        else if(scenario!="interrupt-attack" && (guardian ? has("release") && oldHp>victim.CurrentHealth :
                            ranged ? newArrows.Count>0 : oldHp>victim.CurrentHealth)) next="return";
                        break;
                    case "return":
                        if(active==2 && wish.sqrMagnitude>.01f) next=scenario=="interrupt-return" ? "kill" : "home";
                        break;
                    case "home": if(active==6 && enemy.State==EnemyBase.EnemyState.Wander) next="kill"; break;
                    case "kill":
                        Assert.AreEqual(EnemyBase.EnemyState.Dead,enemy.State);
                        int expectedPrior=scenario=="interrupt-chase" ? 4 : scenario=="interrupt-attack" ? 3 :
                            scenario=="interrupt-return" ? 2 : 6;
                        Assert.AreEqual(expectedPrior,priorActive);
                        Assert.AreEqual(Node.Status.Interrupted,root.Children[priorActive].CurrentStatus);
                        Assert.AreEqual(0,active);
                        Assert.True(has("damaged") && has("died"));
                        if(guardian && scenario=="interrupt-attack") Assert.True(has("cancel"));
                        break;
                }
                if(kill) break;
                if(next!=phase) {
                    phase=next; deadline=Time.unscaledTime+12f;
                    // Provide an off-anchor starting pose so the Return branch must actually walk.
                    if(phase=="return") owner.transform.position=new Vector3(0,0,3);
                }
            }
            var result=new JObject {["version"]=2,["scenario"]=scenario,["damage"]=definition.AttackDamage,["definition"]=file,["controller"]=controller,["configured"]=configured,
                ["move"]=definition.MoveSpeed,["chase"]=definition.ChaseSpeedMultiplier,["arrival"]=definition.ArrivalDistance,
                ["detect"]=definition.DetectionRadius,["deaggro"]=definition.DeaggroRadius,["leash"]=definition.LeashRadius,
                ["range"]=definition.AttackRange,["cooldown"]=definition.AttackCooldownSec,["recovery"]=definition.AttackRecoverySec,
                ["windup"]=definition.AttackWindupSec,["angle"]=definition.MeleeHalfAngleDeg,["frames"]=frames};
            File.WriteAllText(path,result.ToString());
        } finally {
            NetworkEntitySpawner.EditorInstantiateOverride=originalLoader;
            foreach(var arrow in arrows) if(arrow) {
                int id=NetworkEntityManager.GetEntityId(arrow.gameObject);
                if(id>=0) NetworkEntityManager.RemoveEntity(id); else Object.Destroy(arrow.gameObject);
            }
            Server.Instance=previous;
            Time.captureDeltaTime=oldDelta;
            UnityEngine.Random.state=randomState;
            NetworkEntityManager.RemoveEntity(playerId,false); NetworkEntityManager.RemoveEntity(enemyId,false);
            Object.Destroy(services); Object.Destroy(ground); Object.Destroy(definition);
            if(player) Object.Destroy(player); if(owner) Object.Destroy(owner);
        }
        yield return null;
    }
}
#endif
