using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Project-owned copy only. The source FBX remains untouched.
public static class ToonFaceNormalBake
{
    const string Scene = "Assets/_zProject/LookDev/ToonLookDev.unity";
    const string Prefab = "Assets/_Shared/Prefab/Capsule.prefab";
    const string MeshPath = "Assets/_zProject/LookDev/FaceSphereNormals.asset";
    const string SourcePath = "Assets/_zProject/LookDev/FaceSphereNormals.source.json";
    [Serializable] sealed class SourceReference { public string guid; public long localId; }
    static SkinnedMeshRenderer FindFace(GameObject root)
    {
        foreach (var r in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            foreach (var material in r.sharedMaterials)
                if (material && material.name.IndexOf("Head_Character", StringComparison.OrdinalIgnoreCase) >= 0) return r;
        throw new InvalidOperationException("Face renderer not found");
    }
    [MenuItem("SeamlessMMO/Toon/Bake face normals")]
    public static void Bake()
    {
        EditorSceneManager.OpenScene(Scene, OpenSceneMode.Single);
        var sceneFace = FindFace(GameObject.Find("Unity-Chan"));
        var original = sceneFace.sharedMesh;
        if (AssetDatabase.GetAssetPath(original) == MeshPath) throw new InvalidOperationException("Already baked; restore before rebaking");
        if (AssetDatabase.LoadAssetAtPath<Mesh>(MeshPath)) throw new InvalidOperationException("Baked asset exists; restore or resolve first");
        if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(original, out string guid, out long localId)) throw new InvalidOperationException("No source identity");
        var copy = UnityEngine.Object.Instantiate(original);
        copy.name = original.name + "_FaceSphereNormals";
        var vertices = copy.vertices; var normals = copy.normals; var center = original.bounds.center;
        for (int i=0; i<vertices.Length; i++) { var delta=vertices[i]-center; if (delta.sqrMagnitude>1e-10f) normals[i]=delta.normalized; }
        copy.normals=normals;
        AssetDatabase.CreateAsset(copy,MeshPath);
        File.WriteAllText(SourcePath,JsonUtility.ToJson(new SourceReference {guid=guid,localId=localId},true));
        AssetDatabase.ImportAsset(SourcePath);
        Assign(sceneFace,copy);
        EditorSceneManager.MarkSceneDirty(sceneFace.gameObject.scene); EditorSceneManager.SaveScene(sceneFace.gameObject.scene);
        var root=PrefabUtility.LoadPrefabContents(Prefab);
        try { Assign(FindFace(root),copy); PrefabUtility.SaveAsPrefabAsset(root,Prefab); }
        finally { PrefabUtility.UnloadPrefabContents(root); }
        AssetDatabase.SaveAssets();
        Debug.Log("FACE BAKE vertices="+vertices.Length+" original="+AssetDatabase.GetAssetPath(original)+" center="+center+" output="+MeshPath);
    }
    static void Assign(SkinnedMeshRenderer renderer,Mesh mesh)
    {
        renderer.sharedMesh=mesh; EditorUtility.SetDirty(renderer);
    }
    [MenuItem("SeamlessMMO/Toon/Restore face mesh")]
    public static void Restore()
    {
        var reference=JsonUtility.FromJson<SourceReference>(File.ReadAllText(SourcePath));
        var path=AssetDatabase.GUIDToAssetPath(reference.guid); Mesh original=null;
        foreach(var obj in AssetDatabase.LoadAllAssetsAtPath(path)) if(obj is Mesh mesh && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mesh,out string guid,out long id) && guid==reference.guid && id==reference.localId) { original=mesh; break; }
        if(!original) throw new InvalidOperationException("Original mesh not found: "+path);
        EditorSceneManager.OpenScene(Scene,OpenSceneMode.Single); var face=FindFace(GameObject.Find("Unity-Chan")); face.sharedMesh=original; EditorSceneManager.MarkSceneDirty(face.gameObject.scene); EditorSceneManager.SaveScene(face.gameObject.scene);
        var root=PrefabUtility.LoadPrefabContents(Prefab); try { FindFace(root).sharedMesh=original; PrefabUtility.SaveAsPrefabAsset(root,Prefab); } finally { PrefabUtility.UnloadPrefabContents(root); }
        AssetDatabase.SaveAssets(); Debug.Log("FACE RESTORED original="+path+"; baked asset retained for safe rollback");
    }
    public static void Verify()
    {
        EditorSceneManager.OpenScene(Scene,OpenSceneMode.Single);
        var face=FindFace(GameObject.Find("Unity-Chan"));
        var prefab=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(Prefab));
        var prefabFace=FindFace(prefab);
        foreach(var r in new[]{face,prefabFace}) {
            string path=AssetDatabase.GetAssetPath(r.sharedMesh); bool hasBlock=r.HasPropertyBlock();
            Debug.Log("FACE BAKE VERIFY renderer="+r.name+" mesh="+path+" hasPropertyBlock="+hasBlock);
            if(path!=MeshPath || hasBlock) throw new InvalidOperationException("Face renderer lacks baked mesh or has a property block");
        }
    }
    public static void CaptureAnimation()
    {
        EditorSceneManager.OpenScene(Scene,OpenSceneMode.Single);
        var player=GameObject.Find("Unity-Chan"); var animator=player.GetComponentInChildren<Animator>(true); var camera=Camera.main;
        var expectedHead=animator.GetBoneTransform(HumanBodyBones.Head).position; var initialPosition=player.transform.position; var initialRotation=player.transform.rotation;
        Directory.CreateDirectory("P:/Temp/celshade-ref/out/phase3/animation/");
        foreach(var name in new[]{"Idle","Walk"}) {
            string path="Assets/_Shared/ThirdParty/StandardAssetsCharacters/Animations/"+name+".fbx"; AnimationClip clip=null;
            foreach(var obj in AssetDatabase.LoadAllAssetsAtPath(path)) if(obj is AnimationClip c && !c.name.StartsWith("__preview__")) {clip=c;break;}
            if(!clip) throw new InvalidOperationException("No animation "+path);
            AnimationMode.StartAnimationMode();
            for(int i=0;i<3;i++) {
                player.transform.SetPositionAndRotation(initialPosition,initialRotation); float time=clip.length*i/3f; AnimationMode.BeginSampling(); AnimationMode.SampleAnimationClip(animator.gameObject,clip,time); AnimationMode.EndSampling(); player.transform.Rotate(Vector3.up,150f,Space.World); player.transform.position+=expectedHead-animator.GetBoneTransform(HumanBodyBones.Head).position;
                var rt=new RenderTexture(1920,1080,24,RenderTextureFormat.DefaultHDR); camera.targetTexture=rt; camera.Render(); camera.Render(); RenderTexture.active=rt;
                var tex=new Texture2D(1920,1080,TextureFormat.RGBA32,false); tex.ReadPixels(new Rect(0,0,1920,1080),0,0); tex.Apply();
                File.WriteAllBytes("P:/Temp/celshade-ref/out/phase3/animation/"+name+"_"+i+".png",tex.EncodeToPNG());
                RenderTexture.active=null; camera.targetTexture=null; rt.Release(); UnityEngine.Object.DestroyImmediate(rt); UnityEngine.Object.DestroyImmediate(tex);
                Debug.Log("FACE ANIMATION "+name+" time="+time+" length="+clip.length+" head="+animator.GetBoneTransform(HumanBodyBones.Head).position);
            }
            AnimationMode.StopAnimationMode();
        }
    }

}
