var source = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
if (source.path != "Assets/_Client/Scenes/StarterTown/StarterTown.unity" || source.isDirty || UnityEditor.EditorApplication.isPlaying)
    throw new System.InvalidOperationException("Stage4 route probe requires the clean stopped StarterTown source scene.");
var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
var housesRoot = UnityEngine.GameObject.Find("40_Enterable_Residences_20260928");
if (prefab == null || housesRoot == null || housesRoot.transform.childCount != 6) throw new System.InvalidOperationException("Missing route probe inputs.");
var temporary = UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene,UnityEditor.SceneManagement.NewSceneMode.Additive);
var actor = new UnityEngine.GameObject("__Stage4OfflineRouteProbe");
UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(actor,temporary);
var capsule = actor.AddComponent<UnityEngine.CapsuleCollider>();
UnityEditor.EditorUtility.CopySerialized(prefab.GetComponent<UnityEngine.CapsuleCollider>(),capsule);
var movement = actor.AddComponent<PlayerMovement>();
UnityEditor.EditorUtility.CopySerialized(prefab.GetComponent<PlayerMovement>(),movement);
movement.enabled=false;
typeof(PlayerMovement).GetMethod("Awake",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(movement,null);
movement.SetSimulationPaused(false);
const string outputDirectory = @"P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage4-20260930";
var routeA = new System.Collections.Generic.List<object>();
var routeB = new System.Collections.Generic.List<object>();
var checkpointsA = new System.Collections.Generic.List<string>();
var checkpointsB = new System.Collections.Generic.List<string>();
var checks = new System.Collections.Generic.List<object>();
var currentA = UnityEngine.Vector3.zero;
var currentB = UnityEngine.Vector3.zero;
int owner(UnityEngine.Vector3 p) => p.x < -255f ? 22 : p.x >= -10f ? 23 : p.z < -100f ? 24 : 21;
int mask=~((1<<1)|(1<<2)|(1<<4)|(1<<5));
// Runtime advances to the next point from up to 0.45 m away. Reserve a further 0.20 m
// so a waypoint close to a wall cannot pass this probe by teleporting into that wall.
const float arrivalClearance = .65f;
var capsulePointsMethod = typeof(PlayerMovement).GetMethod("GetCapsulePoints",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
if(capsulePointsMethod == null) throw new System.InvalidOperationException("PlayerMovement capsule geometry is unavailable.");
var capsuleArgs = new object[]{UnityEngine.Vector3.zero,UnityEngine.Vector3.zero,UnityEngine.Vector3.zero,0f};
var overlapBuffer = new UnityEngine.Collider[128];
var terrainColliders = UnityEngine.Object.FindObjectsByType<UnityEngine.TerrainCollider>(UnityEngine.FindObjectsSortMode.None);
if(terrainColliders.Length==0)throw new System.InvalidOperationException("The source scene has no TerrainCollider for outdoor route grounding.");
bool overlapsNonTerrain(UnityEngine.Vector3 position,float extraRadius)
{
    capsuleArgs[0]=position;
    capsulePointsMethod.Invoke(movement,capsuleArgs);
    var originalPoint1=(UnityEngine.Vector3)capsuleArgs[1];
    var originalPoint2=(UnityEngine.Vector3)capsuleArgs[2];
    float originalRadius=(float)capsuleArgs[3];
    var axis=(originalPoint1-originalPoint2).normalized;
    float oldHalfSegment=UnityEngine.Vector3.Distance(originalPoint1,originalPoint2)*.5f;
    float newHalfSegment=UnityEngine.Mathf.Max(0f,oldHalfSegment-extraRadius);
    // Shrink the straight segment as the radius grows. Keep the capsule feet at
    // their original height without adding a 1.3 m false-positive head extension.
    var center=(originalPoint1+originalPoint2)*.5f+axis*(newHalfSegment-oldHalfSegment+extraRadius);
    var point1=center+axis*newHalfSegment;
    var point2=center-axis*newHalfSegment;
    float radius=originalRadius+extraRadius;
    bool previous=capsule.enabled;
    capsule.enabled=false;
    int count;
    try{count=UnityEngine.Physics.OverlapCapsuleNonAlloc(point1,point2,radius,overlapBuffer,mask,UnityEngine.QueryTriggerInteraction.Ignore);}
    finally{capsule.enabled=previous;}
    if(count==overlapBuffer.Length)throw new System.InvalidOperationException("Route clearance collider buffer was exhausted at "+position);
    for(int i=0;i<count;i++)if(overlapBuffer[i]!=null && !(overlapBuffer[i] is UnityEngine.TerrainCollider))return true;
    return false;
}
UnityEngine.Vector3 ground(float x,float z)
{
    UnityEngine.Physics.SyncTransforms();
    var ray=new UnityEngine.Ray(new UnityEngine.Vector3(x,250,z),UnityEngine.Vector3.down);
    UnityEngine.RaycastHit hit;
    float groundHeight=float.NegativeInfinity;
    foreach(var terrain in terrainColliders)
    {
        if(terrain==null||!terrain.enabled||!terrain.Raycast(ray,out hit,400f))continue;
        if(hit.point.y>groundHeight)groundHeight=hit.point.y;
    }
    if(float.IsNegativeInfinity(groundHeight))throw new System.InvalidOperationException("Missing Terrain ground at "+x+","+z);
    var waypoint=new UnityEngine.Vector3(x,groundHeight+1.05f,z);
    if(overlapsNonTerrain(waypoint,0f))throw new System.InvalidOperationException("Ground waypoint overlaps a non-Terrain collider at "+waypoint);
    return waypoint;
}
bool canWalk(UnityEngine.Vector3 from,UnityEngine.Vector3 to)
{
    // Teleport and CapsuleCast do not report initial penetration. Check both the real
    // capsule and its arrival-tolerance envelope before and throughout the walk.
    if(overlapsNonTerrain(from,0f)||overlapsNonTerrain(from,arrivalClearance)||
       overlapsNonTerrain(to,0f)||overlapsNonTerrain(to,arrivalClearance))return false;
    movement.Teleport(from);
    UnityEngine.Physics.SyncTransforms();
    if(!movement.SnapToGround(3f)||System.Math.Abs(actor.transform.position.y-from.y)>.35f||
       overlapsNonTerrain(actor.transform.position,arrivalClearance))return false;
    for(int tick=0;tick<System.Math.Max(160,(int)(UnityEngine.Vector3.Distance(from,to)*15)+90);tick++)
    {
        var delta=to-actor.transform.position;delta.y=0;
        if(delta.magnitude<.18f)return System.Math.Abs(actor.transform.position.y-to.y)<1.5f &&
            !overlapsNonTerrain(actor.transform.position,arrivalClearance);
        var input=delta.normalized;
        movement.Move(input.x,input.z,false,false,1f/60f);
        if(actor.transform.position.y<from.y-10||overlapsNonTerrain(actor.transform.position,arrivalClearance))return false;
    }
    return false;
}
// Run as a Unity Editor C# evaluation in the clean StarterTown source scene.
// The same capsule, ground, clearance and 60 Hz movement checks as plan-routes-safe.cs
// are used for the only new EnemyReturn route legs; this never saves a scene.
const string negativeRoutePath = @"P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage4-20260930\routes-safe.json";
const string negativeProofPath = @"P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage4-20260930\negative-enemy-route-validation.json";
try
{
    var route = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(negativeRoutePath));
    var points = (Newtonsoft.Json.Linq.JArray)route["roles"]["A"]["points"];
    int slimeIndex = -1;
    for (int index = 0; index < points.Count; index++)
        if ((string)points[index]["action"] == "EnemyAttack" &&
            (string)points[index]["targetEntityKind"] == "StarterTownSlime")
        { slimeIndex = index; break; }
    if (slimeIndex < 1) throw new System.InvalidOperationException("The approved safe route lacks an East slime predecessor.");
    UnityEngine.Vector3 predecessor = new UnityEngine.Vector3(
        (float)points[slimeIndex - 1]["x"], (float)points[slimeIndex - 1]["y"],
        (float)points[slimeIndex - 1]["z"]);
    UnityEngine.Vector3 lure = ground(4f, 35f);
    UnityEngine.Vector3 seam = ground(2f, 35f);
    UnityEngine.Vector3 destination = ground(-12f, 35f);
    var legs = new[] { (from: predecessor, to: lure), (from: lure, to: seam),
        (from: seam, to: destination) };
    var legResults = new System.Collections.Generic.List<object>();
    for (int index = 0; index < legs.Length; index++)
    {
        bool passed = canWalk(legs[index].from, legs[index].to);
        legResults.Add(new { index, from = legs[index].from.ToString("F3"),
            to = legs[index].to.ToString("F3"), passed });
        if (!passed) throw new System.InvalidOperationException("EnemyReturn route leg " + index + " is not walkable.");
    }
    if (owner(predecessor) != 23 || owner(lure) != 23 || owner(seam) != 23 ||
        owner(destination) != 21)
        throw new System.InvalidOperationException("EnemyReturn route owner sequence is not East to Central.");
    string routeHash;
    using (var sha = System.Security.Cryptography.SHA256.Create())
        routeHash = System.BitConverter.ToString(sha.ComputeHash(
            System.IO.File.ReadAllBytes(negativeRoutePath))).Replace("-", "").ToLowerInvariant();
    var proof = new { status = "passed", sourceScene = source.path,
        sourceDirty = source.isDirty, safeRoutePath = negativeRoutePath,
        safeRouteSha256 = routeHash,
        slimeIndex, legs = legResults };
    System.IO.File.WriteAllText(negativeProofPath,
        Newtonsoft.Json.JsonConvert.SerializeObject(proof, Newtonsoft.Json.Formatting.Indented));
    return proof;
}
catch (System.Exception error)
{
    System.IO.File.WriteAllText(negativeProofPath,
        Newtonsoft.Json.JsonConvert.SerializeObject(new { status = "failed", reason = error.Message,
            sourceScene = source.path, sourceDirty = source.isDirty }, Newtonsoft.Json.Formatting.Indented));
    throw;
}
finally
{
    UnityEditor.SceneManagement.EditorSceneManager.CloseScene(temporary, true);
    UnityEngine.SceneManagement.SceneManager.SetActiveScene(source);
}
