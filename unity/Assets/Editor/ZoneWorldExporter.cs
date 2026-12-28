using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.SceneManagement;
using UnityEngine;
using Seamless.EditorTools;
using Catalog = Seamless.Gameplay.StarterTownGameplayCatalog;
using Obj = UnityEngine.Object;
using Format = ZoneWorldExporterFormat;

public sealed class ZoneWorldExporter
{
    readonly Format.Geometry geometry = new Format.Geometry();
    readonly SortedDictionary<string,object> assets = new SortedDictionary<string,object>(StringComparer.Ordinal);
    readonly SortedSet<string> dependencies = new SortedSet<string>(StringComparer.Ordinal);
    readonly Dictionary<string,int[]> assetChunks = new Dictionary<string,int[]>();
    readonly HashSet<string> sceneShapes = new HashSet<string>();
    readonly List<object> nodes = new List<object>();
    readonly List<object> scenes = new List<object>();
    readonly SortedDictionary<string,string> prefabs = new SortedDictionary<string,string>(StringComparer.Ordinal);
    readonly SortedSet<string> external = new SortedSet<string>(StringComparer.Ordinal);
    readonly Dictionary<Obj,string> ids = new Dictionary<Obj,string>();

    [MenuItem("Tools/Zone/Export world pack")]
    public static void Export()
    {
        var args = Environment.GetCommandLineArgs();
        string Arg(string key) { int i = Array.IndexOf(args,key); return i < 0 ? null : args[i+1]; }
        var destination = Arg("-zonePackOut");
        if (destination == null && !Application.isBatchMode)
            destination = EditorUtility.SaveFilePanel("New version directory", "", "zone-v1", "");
        if (string.IsNullOrWhiteSpace(destination)) throw new ArgumentException("Supply -zonePackOut <new directory>");
        var names = (Arg("-zoneScenes") ?? "StarterTownCore,StarterTownEast,StarterTownSouth,StarterTownWest").Split(',');
        new ZoneWorldExporter().Run(names,Path.GetFullPath(destination));
    }

    static float[] V(Vector3 v) => new[]{v.x,v.y,v.z};
    // Seamless.Editor は Unity.Behavior を参照していないので、BehaviorGraph 型に触れずシリアライズ値で有無を確かめる。
    static bool HasBehaviorGraph(EnemyDefinition definition)
    {
        using var serialized = new SerializedObject(definition);
        var property = serialized.FindProperty("behaviorGraph");
        if (property == null) throw new InvalidDataException("EnemyDefinition.behaviorGraph field missing");
        return property.objectReferenceValue != null;
    }
    static float[] Q(Quaternion q) => new[]{q.x,q.y,q.z,q.w};
    internal static byte[] ReadAdminCatalog()
    {
        var enemies = Resources.Load<AdminEnemyCatalog>(AdminEnemyCatalog.ResourcePath);
        var scenes = Resources.Load<AdminWorldSceneCatalog>(AdminWorldSceneCatalog.ResourcePath);
        if (enemies == null || scenes == null)
            throw new InvalidDataException("Missing Resources/Admin/EnemyCatalog or Resources/Admin/WorldScenes");
        var rows = new List<(string, string, string)>();
        using (var serialized = new SerializedObject(scenes))
        {
            var entries = serialized.FindProperty("_scenes");
            if (entries == null || !entries.isArray)
                throw new InvalidDataException("AdminWorldSceneCatalog._scenes array missing");
            for (int i = 0; i < entries.arraySize; ++i)
            {
                var entry = entries.GetArrayElementAtIndex(i);
                rows.Add((entry.FindPropertyRelative("ZoneName").stringValue,
                          entry.FindPropertyRelative("ClientScene").stringValue,
                          entry.FindPropertyRelative("ServerScene").stringValue));
            }
        }
        return Format.AdminCatalog(enemies.Definitions.Where(e => e != null)
            .Select(e => (e.EnemyId, AssetId(e))), rows);
    }

    static string AssetId(Obj o)
    {
        if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o,out string guid,out long local))
            throw new InvalidDataException("No persistent ID for " + o.name);
        return Format.StableId(guid,unchecked((ulong)local),"asset");
    }
    string Reference(Obj o)
    {
        if (!o) return null;
        if (ids.TryGetValue(o,out var id)) return id;
        var path = AssetDatabase.GetAssetPath(o);
        if (!string.IsNullOrEmpty(path)) dependencies.Add(path);
        var persistent = AssetId(o);
        external.Add(persistent);
        return persistent;
    }

    // Non-null references needed by scene gameplay or exported game definitions.
    static bool UsesGameplayReference(Obj source, string field)
    {
        if (source is ScriptableObject) return true;
        if (source is GatewayConnector) return field == "adventureWorldLayout";
        if (source is ServerMovementSystem) return field == "_spawnPoint" && EditorUtility.IsPersistent(source);
        if (source is EnemyFieldDirector || source is AdventureTrailNodeMarker) return field == "layout";
        if (source is EnemySpawner || source is EnemyBase) return field == "definition";
        return false;
    }

    // Explicitly allow only deployment-independent configuration in a distributable world pack.
    static readonly HashSet<string> ConnectorFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "zoneIntId", "adventureWorldLayout", "playerMaxHealth",
        "playerRespawnDelaySec", "playerRespawnPosition", "maximumPlayerVisibilityDistance",
        "maximumVisibleOtherPlayers", "visibilityHysteresis", "maximumVisibleGhosts",
        "interestRefreshIntervalSec", "nearTierMaxDistance", "midTierMaxDistance",
        "nearTierDivisor", "midTierDivisor", "farTierDivisor",
        "drainWaveIntervalSec", "drainWaveMaxIntervalSec", "zoneOutboxMaximumActivePlacements",
        "zoneOutboxMaximumPendingEvents", "zoneOutboxMaximumPendingPayloadBytes", "zoneOutboxMaximumOldestAgeSeconds",
        "zoneOutboxMaximumJournalBytes",
    };

    internal SortedDictionary<string,object> Fields(Obj source)
    {
        var fields = new SortedDictionary<string,object>(StringComparer.Ordinal);
        using (var so = new SerializedObject(source))
        {
            var p = so.GetIterator();
            bool descend = true;
            while (p.Next(descend))
            {
                descend = p.propertyType == SerializedPropertyType.Generic;
                if (source is GatewayConnector)
                {
                    if (p.propertyPath == "zoneOutboxStorageRoot" || p.propertyPath == "zoneOutboxLeaseAddress")
                    {
                        fields.Add(p.propertyPath + "Configured", !string.IsNullOrWhiteSpace(p.stringValue));
                        continue;
                    }
                    if (!ConnectorFields.Contains(p.propertyPath)) continue;
                }
                if (p.propertyPath.StartsWith("m_",StringComparison.Ordinal)) continue;
                object value;
                switch (p.propertyType)
                {
                    case SerializedPropertyType.Generic: continue;
                    case SerializedPropertyType.Integer: value=p.longValue; break;
                    case SerializedPropertyType.ArraySize: case SerializedPropertyType.Enum: case SerializedPropertyType.LayerMask: value=p.intValue; break;
                    case SerializedPropertyType.Bounds: value=new {center=V(p.boundsValue.center),size=V(p.boundsValue.size)}; break;
                    case SerializedPropertyType.Boolean: value=p.boolValue; break;
                    case SerializedPropertyType.Float: value=p.doubleValue; break;
                    case SerializedPropertyType.String: value=p.stringValue; break;
                    case SerializedPropertyType.Vector3: value=V(p.vector3Value); break;
                    case SerializedPropertyType.Vector2: value=new[]{p.vector2Value.x,p.vector2Value.y}; break;
                    case SerializedPropertyType.Color: var c=p.colorValue; value=new[]{c.r,c.g,c.b,c.a}; break;
                    case SerializedPropertyType.Quaternion: value=Q(p.quaternionValue); break;
                    case SerializedPropertyType.ObjectReference:
                        bool required=UsesGameplayReference(source,p.propertyPath);
                        // Omit editor/presentation links. Keep the consumed spawn pointer explicitly null.
                        if(!required && source is ServerMovementSystem && p.propertyPath=="_spawnPoint") { value=null; break; }
                        if(!required && p.objectReferenceValue) continue;
                        var target=p.objectReferenceValue;
                        bool unresolved=target ? !ids.ContainsKey(target) && !EditorUtility.IsPersistent(target)
                            : p.objectReferenceInstanceIDValue!=0;
                        string reference=target && !unresolved ? Reference(target) : null;
                        value=Format.ReferenceField(reference,unresolved,required,
                            source.name+" ("+source.GetType().Name+")."+p.propertyPath,message=>Debug.LogWarning(message,source));
                        break;
                    default: throw new InvalidDataException(source.name+" unsupported "+p.propertyPath+" "+p.propertyType);
                }
                fields.Add(p.propertyPath,value);
            }
        }
        return fields;
    }

    static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);
    string MeshData(Mesh m)
    {
        if (!m) throw new InvalidDataException("Missing collider mesh");
        string id=Reference(m);
        sceneShapes.Add(id);
        if (assets.ContainsKey(id)) return id;
        var vertices=m.vertices;
        foreach(var v in vertices) if(!Finite(v.x)||!Finite(v.y)||!Finite(v.z)) throw new InvalidDataException("Nonfinite vertex "+id);
        int vertex=geometry.Add(1,vertices.Length,12,w=>{foreach(var v in vertices){w.Write(v.x);w.Write(v.y);w.Write(v.z);}});
        var indices=new List<int>();
        var ranges=new List<(int first,int count)>();
        for(int i=0;i<m.subMeshCount;i++)
        {
            if(m.GetTopology(i)!=MeshTopology.Triangles) throw new InvalidDataException("Non-triangle mesh "+id);
            var tri=m.GetTriangles(i);
            if(tri.Length%3!=0 || tri.Any(index=>index<0 || index>=vertices.Length)) throw new InvalidDataException("Invalid mesh indices "+id);
            ranges.Add((indices.Count/3,tri.Length/3));
            indices.AddRange(tri);
        }
        int triangle=geometry.Add(2,indices.Count/3,12,w=>{foreach(var i in indices) w.Write(i);});
        int submesh=geometry.Add(3,ranges.Count,8,w=>{foreach(var r in ranges){w.Write(r.first);w.Write(r.count);}});
        assetChunks.Add(id,new[]{vertex,triangle,submesh});
        assets.Add(id,new {kind="mesh",vertex,triangle,submesh});
        return id;
    }
    string TerrainDataRef(TerrainData t)
    {
        if (!t) throw new InvalidDataException("Missing terrain");
        string id=Reference(t);
        sceneShapes.Add(id);
        if(assets.ContainsKey(id)) return id;
        int n=t.heightmapResolution,h=t.holesResolution;
        var samples=t.GetHeights(0,0,n,n);
        int height=geometry.Add(4,checked(n*n),4,w=>{foreach(float f in samples){if(!Finite(f))throw new InvalidDataException("Nonfinite height "+id);w.Write(f);}});
        var surface=t.GetHoles(0,0,h,h);
        var bits=new byte[(checked(h*h)+7)/8];
        for(int z=0;z<h;z++) for(int x=0;x<h;x++) if(!surface[z,x]) bits[(z*h+x)/8]|=(byte)(1<<((z*h+x)%8));
        int holes=geometry.Add(5,bits.Length,1,w=>w.Write(bits));
        int centerHeight=geometry.Add(6,checked(h*h),4,w=>{
            for(int z=0;z<h;z++) for(int x=0;x<h;x++) {
                float reference=t.GetInterpolatedHeight((x+0.5f)/h,(z+0.5f)/h);
                if(!Finite(reference)) throw new InvalidDataException("Nonfinite terrain center "+id);
                w.Write(reference);
            }
        });
        assetChunks.Add(id,new[]{height,holes,centerHeight});
        assets.Add(id,new {kind="terrain",size=V(t.size),n,h,height,holes,centerHeight});
        return id;
    }
    object Shape(Collider c)
    {
        object data;
        if(c is BoxCollider b) data=new {center=V(b.center),size=V(b.size)};
        else if(c is SphereCollider s) data=new {center=V(s.center),radius=s.radius};
        else if(c is CapsuleCollider k) data=new {center=V(k.center),radius=k.radius,height=k.height,direction=k.direction};
        else if(c is MeshCollider m) data=new {mesh=MeshData(m.sharedMesh),convex=m.convex,cooking=(int)m.cookingOptions};
        else if(c is TerrainCollider t) data=new {terrain=TerrainDataRef(t.terrainData)};
        else throw new InvalidDataException("Unsupported "+c.GetType().Name);
        return new {id=ids[c],type=c.GetType().Name,enabled=c.enabled,trigger=c.isTrigger,contactOffset=c.contactOffset,material=Reference(c.sharedMaterial),data};
    }
    void Index(Transform t,string guid,string path)
    {
        ulong local=GlobalObjectId.GetGlobalObjectIdSlow(t.gameObject).targetObjectId;
        var id=Format.StableId(guid,local,path);
        ids[t.gameObject]=id;
        int i=0;
        foreach(var c in t.GetComponents<Component>())
        {
            int slot=i++;
            if(!c) { Debug.LogWarning("Skipping missing component slot "+slot+" on "+t.name,t); continue; }
            ids[c]=id+"#"+slot.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        for(i=0;i<t.childCount;i++) Index(t.GetChild(i),guid,path+"/"+i.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    static readonly HashSet<string> SpawnStripped = new HashSet<string>(StringComparer.Ordinal) {
        "PlayerController","PlayerInput","PlayerAvatarPresenter","ProceduralLocomotionAnimator","SpringBone","SpringBonePivot",
        "SpringCapsuleCollider","SpringSphereCollider","SpringPanelCollider","SpringManager","ForceProvider"
    };
    void Node(Transform t,string parent,string scope)
    {
        var matrix=t.localToWorldMatrix;
        var scripts=t.GetComponents<MonoBehaviour>().Where(c=>c && (c.GetType().Assembly.GetName().Name=="Seamless.Server" ||
            c.GetType().Assembly.GetName().Name=="Seamless.Shared")).Where(c=>!scope.StartsWith("Entity/",StringComparison.Ordinal) || !SpawnStripped.Contains(c.GetType().Name));
        nodes.Add(new {id=ids[t.gameObject],parent,scope,name=t.name,active=t.gameObject.activeSelf,activeInHierarchy=t.gameObject.activeInHierarchy,
            layer=t.gameObject.layer,position=V(t.localPosition),components=t.GetComponents<Component>().Where(c=>c).Select(c=>ids[c]).ToArray(),rotation=Q(t.localRotation),scale=V(t.localScale),
            matrix=Enumerable.Range(0,16).Select(i=>matrix[i/4,i%4]).ToArray(),shapes=t.GetComponents<Collider>().Select(Shape).ToArray(),
            scripts=scripts.Select(c=>new {id=ids[c],type=c.GetType().FullName,enabled=c.enabled,fields=Fields(c)}).ToArray()});
        for(int i=0;i<t.childCount;i++) Node(t.GetChild(i),ids[t.gameObject],scope);
    }

    public static void BakePreviewScene(UnityEngine.SceneManagement.Scene scene)
    {
        if (!EditorSceneManager.IsPreviewScene(scene))
            throw new InvalidOperationException("World export requires an isolated preview scene");
        var systems=scene.GetRootGameObjects().SelectMany(r=>r.GetComponentsInChildren<ServerMovementSystem>(true)).ToArray();
        // The build processor selects and validates the scene marker, bakes its values, then destroys its GameObject.
        new SpawnPointBuildProcessor().OnProcessScene(scene,null);
        foreach(var system in systems)
            if(system) system.AssignSpawnPointForEditor(null); // Clear only the consumed editor pointer, retaining the bake.
    }
    void Run(string[] names,string output)
    {
        var repo=Directory.GetParent(Application.dataPath).Parent.FullName;
        if(output.StartsWith(repo+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) Debug.LogWarning("World pack destination inside repository");
        if(Directory.Exists(output)||File.Exists(output)) throw new IOException("Destination exists: "+output);
        foreach(var name in names.OrderBy(s=>s,StringComparer.Ordinal))
        {
            string path=name.StartsWith("Assets/",StringComparison.Ordinal)?name:"Assets/_Server/Scenes/StarterTownZones/"+name+".unity";
            string guid=AssetDatabase.AssetPathToGUID(path);
            if(string.IsNullOrEmpty(guid)) throw new InvalidDataException(path);
            dependencies.Add(path);
            var scene=EditorSceneManager.OpenPreviewScene(path);
            try
            {
                var before=scene.GetRootGameObjects();
                var markers=before.SelectMany(r=>r.GetComponentsInChildren<PlayerSpawnPoint>(true)).Select(p=>new {position=V(p.Position),threshold=p.FallThresholdY}).ToArray();
                BakePreviewScene(scene);
                var roots=scene.GetRootGameObjects().OrderBy(r=>r.transform.GetSiblingIndex()).ToArray();
                var registrar=roots.SelectMany(r=>r.GetComponentsInChildren<ZoneManagerRegistrar>(true)).Single();
                var origin=roots.SelectMany(r=>r.GetComponentsInChildren<ServerZoneCoordinateOrigin>(true)).SingleOrDefault();
                var connector=roots.SelectMany(r=>r.GetComponentsInChildren<GatewayConnector>(true)).Single();
                    bool bakedNavMesh=AssetDatabase.GetDependencies(path,true).Any(dep=>AssetDatabase.GetMainAssetTypeAtPath(dep)==typeof(UnityEngine.AI.NavMeshData));
                sceneShapes.Clear();
                int initialNodes=nodes.Count;
                for(int i=0;i<roots.Length;i++) Index(roots[i].transform,guid,i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                foreach(var r in roots) Node(r.transform,null,guid);
                long geometryBytes=sceneShapes.SelectMany(id=>assetChunks[id]).Sum(index=>geometry.PayloadSize(index));
                scenes.Add(new {guid,bakedNavMesh,logicalZone=registrar.ZoneName,defaultId=connector.ZoneIntId,
                    origin=origin?new[]{origin.OriginX,origin.OriginY,origin.OriginZ}:new double[3],markers,geometryBytes,nodeCount=nodes.Count-initialNodes});
                Debug.Log(path+" nodes="+(nodes.Count-initialNodes)+" geometry payload bytes="+geometryBytes);
            }
            finally {EditorSceneManager.ClosePreviewScene(scene);}
        }
        var settings=AddressableAssetSettingsDefaultObject.Settings;
        dependencies.Add(AssetDatabase.GetAssetPath(settings));
        foreach(var group in settings.groups.Where(g=>g)) dependencies.Add(AssetDatabase.GetAssetPath(group));
        foreach(var e in settings.groups.Where(g=>g).SelectMany(g=>g.entries).Where(e=>e.address.StartsWith("Entity/",StringComparison.Ordinal)).OrderBy(e=>e.address,StringComparer.Ordinal))
        {
            var p=AssetDatabase.LoadAssetAtPath<GameObject>(e.AssetPath);
            if(!p) throw new InvalidDataException(e.address);
            dependencies.Add(e.AssetPath);
            Index(p.transform,e.guid,"0");
            prefabs.Add(e.address,ids[p]);
            Node(p.transform,null,e.address);
        }
        foreach(var required in new[]{"Entity/Player","Entity/Enemy","Entity/Arrow"}) if(!prefabs.ContainsKey(required)) throw new InvalidDataException(required);
        foreach(var type in new[]{"EnemyFieldLayout","EnemyDefinition","AdventureWorldLayout"})
        foreach(var guid in AssetDatabase.FindAssets("t:"+type).OrderBy(x=>x,StringComparer.Ordinal))
        {
            string p=AssetDatabase.GUIDToAssetPath(guid);
            var asset=AssetDatabase.LoadMainAssetAtPath(p);
            dependencies.Add(p);
            assets.Add(AssetId(asset),new {kind=type,name=asset.name,fields=Fields(asset)});
        }
        var zones=StarterTownZoneTopology.AllZones;
        assets.Add("StarterTownTopology",new {kind="catalog",zones,neighbors=zones.Select(z=>new {zone=z.Name,
            targets=zones.Where(t=>StarterTownZoneTopology.AreNeighbors(z.Name,t.Name)).Select(t=>t.Name).ToArray()}).ToArray(),
            services=Catalog.ServicePoints,gather=Catalog.GatherPoints,fingerprint=Catalog.Fingerprint});
        assets.Add("VerificationAreaLayout",new {kind="catalog",groundSize=VerificationAreaLayout.GroundSize,
            spawn=V(VerificationAreaLayout.PlayerSpawnPosition),boundary=V(VerificationAreaLayout.BoundaryCenter),
            size=V(VerificationAreaLayout.BoundarySize),zone1=V(VerificationAreaLayout.Zone1GroundCenter),zone2=V(VerificationAreaLayout.Zone2GroundCenter)});
        foreach(var d in AssetDatabase.FindAssets("t:EnemyDefinition").Select(g=>AssetDatabase.LoadAssetAtPath<EnemyDefinition>(AssetDatabase.GUIDToAssetPath(g))))
        {
            if(string.IsNullOrWhiteSpace(d.PrefabKey) || !prefabs.ContainsKey(d.PrefabKey) ||
                (!string.IsNullOrWhiteSpace(d.ProjectileKey) && !prefabs.ContainsKey(d.ProjectileKey)))
                throw new InvalidDataException("Enemy definition has unresolved prefab key: "+d.name);
            if(!HasBehaviorGraph(d))
                Debug.LogWarning("Enemy definition has no behavior graph; AI will be disabled: "+d.name);
        }
        var defaultLayout=Resources.Load<EnemyFieldLayout>(EnemyFieldDirector.DefaultLayoutResourcePath);
        string defaultEnemyLayout=defaultLayout ? AssetId(defaultLayout) : null;
        if(defaultEnemyLayout!=null && !assets.ContainsKey(defaultEnemyLayout))
            throw new InvalidDataException("Default enemy layout was not exported");
        foreach(var source in new[]{"ZoneWorldExporter","ZoneWorldExporterFormat","StarterTownGameplayCatalog","StarterTownZoneRouter","VerificationAreaLayout","SpawnPointBuildProcessor"})
            foreach(var guid in AssetDatabase.FindAssets(source+" t:MonoScript")) dependencies.Add(AssetDatabase.GUIDToAssetPath(guid));
        var settingsHashes=new[]{"ProjectSettings/DynamicsManager.asset","ProjectSettings/TagManager.asset","ProjectSettings/ProjectSettings.asset","Packages/packages-lock.json"}.Select(path=>new {path,sha256=Format.Digest(File.ReadAllBytes(Path.Combine(Directory.GetParent(Application.dataPath).FullName,path)))}).ToArray();
        var deps=AssetDatabase.GetDependencies(dependencies.ToArray(),true).OrderBy(x=>x,StringComparer.Ordinal)
            .Select(path=>new {path,guid=AssetDatabase.AssetPathToGUID(path),hash=AssetDatabase.GetAssetDependencyHash(path).ToString()}).ToArray();
        string temp=output+".tmp-"+Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(temp);
        try
        {
            var blobs=new List<object>();
            void Blob(string name,string type,int count,byte[] bytes)
            {
                File.WriteAllBytes(Path.Combine(temp,name),bytes);
                blobs.Add(new {name,type,count,size=bytes.LongLength,sha256=Format.Digest(bytes)});
            }
            Blob("geometry.bin","geometry",geometry.Count,geometry.Bytes());
            Blob("world.json","world",nodes.Count,Format.Utf8.GetBytes(Format.Json(new {nodes,assets,prefabs,external})));
            var manifest=new {schemaMajor=1,schemaMinor=0,toolVersion=1,editor=Application.unityVersion,coordinates="Unity LH Y-up metres",scenes,defaultEnemyLayout,dependencies=deps,settingsHashes,blobs};
            File.WriteAllText(Path.Combine(temp,"manifest.json"),Format.Json(manifest),Format.Utf8);
            File.WriteAllBytes(Path.Combine(temp,Format.AdminCatalogFile),ReadAdminCatalog());
            Directory.Move(temp,output);
            Debug.Log("Exported "+nodes.Count+" nodes and "+geometry.Count+" chunks to "+output);
        }
        finally {if(Directory.Exists(temp)) Directory.Delete(temp,true);}
    }
}
