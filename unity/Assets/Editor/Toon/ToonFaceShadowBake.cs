using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Produces a project-owned UV-space threshold map from the skinned face and front hair.
public static class ToonFaceShadowBake
{
    const string Output = "Assets/_zProject/LookDev/FaceShadowMap.png";
    const int Size = 512;
    [MenuItem("SeamlessMMO/Toon/Bake face shadow map")]
    public static void Bake()
    {
        var root = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        foreach (var b in root.GetComponentsInChildren<MonoBehaviour>(true)) b.enabled = false;
        var animator = root.GetComponentInChildren<Animator>(true);
        var clip = AssetDatabase.LoadAllAssetsAtPath("Assets/_Shared/ThirdParty/StandardAssetsCharacters/Animations/Idle.fbx").OfType<AnimationClip>().First(c => !c.name.StartsWith("__preview"));
        AnimationMode.StartAnimationMode(); AnimationMode.BeginSampling(); AnimationMode.SampleAnimationClip(animator.gameObject, clip, 0.7f); AnimationMode.EndSampling();
        var rs = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        var face = rs.First(r => r.name == "Head_Def"); var hair = rs.First(r => r.name == "hairFront");
        var sphere = new Mesh(); face.BakeMesh(sphere);
        var baked = face.sharedMesh;
        var sourcePath = AssetDatabase.GUIDToAssetPath("f2c836f3e5c029140a0cc913d7df766a");
        var source = AssetDatabase.LoadAllAssetsAtPath(sourcePath).OfType<Mesh>().First(m => AssetDatabase.TryGetGUIDAndLocalFileIdentifier(m, out string g, out long id) && id == -6576017838004338160L);
        face.sharedMesh = source; var original = new Mesh(); face.BakeMesh(original); face.sharedMesh = baked;
        var hairMesh = new Mesh(); hair.BakeMesh(hairMesh);
        var colliderObject = new GameObject("temporary hair projection");
        colliderObject.transform.SetPositionAndRotation(hair.transform.position, hair.transform.rotation); colliderObject.transform.localScale = hair.transform.lossyScale;
        var collider = colliderObject.AddComponent<MeshCollider>(); collider.sharedMesh = hairMesh;
        var wasBackfaces = Physics.queriesHitBackfaces; Physics.queriesHitBackfaces = true; Physics.SyncTransforms();
        var vertices = original.vertices; var spherical = sphere.normals; var uv = original.uv; var indices = original.triangles;
        var pixels = Enumerable.Repeat(new Color32(255,255,0,255), Size*Size).ToArray(); var covered = new bool[pixels.Length];
        var forward = root.transform.forward;
        int written=0, hairHits=0;
        for (int t=0; t<indices.Length; t+=3) {
            int a=indices[t], b=indices[t+1], c=indices[t+2]; Vector2 p=uv[a]*(Size-1), q=uv[b]*(Size-1), s=uv[c]*(Size-1);
            float denom=(q.y-s.y)*(p.x-s.x)+(s.x-q.x)*(p.y-s.y); if(Mathf.Abs(denom)<1e-7f) continue;
            int minX=Mathf.Max(0,Mathf.FloorToInt(Mathf.Min(p.x,Mathf.Min(q.x,s.x)))); int maxX=Mathf.Min(Size-1,Mathf.CeilToInt(Mathf.Max(p.x,Mathf.Max(q.x,s.x))));
            int minY=Mathf.Max(0,Mathf.FloorToInt(Mathf.Min(p.y,Mathf.Min(q.y,s.y)))); int maxY=Mathf.Min(Size-1,Mathf.CeilToInt(Mathf.Max(p.y,Mathf.Max(q.y,s.y))));
            for(int y=minY;y<=maxY;y++) for(int x=minX;x<=maxX;x++) {
                float wa=((q.y-s.y)*(x-s.x)+(s.x-q.x)*(y-s.y))/denom, wb=((s.y-p.y)*(x-s.x)+(p.x-s.x)*(y-s.y))/denom, wc=1-wa-wb;
                if(wa<0 || wb<0 || wc<0) continue; int ix=y*Size+x;
                var local=vertices[a]*wa+vertices[b]*wb+vertices[c]*wc;
                var n=(spherical[a]*wa+spherical[b]*wb+spherical[c]*wc).normalized;
                var nw=face.transform.TransformDirection(n).normalized;
                float[] threshold={1,1};
                for(int side=0;side<2;side++) for(int step=0;step<=16;step++) {
                    float angle=180f*step/16f; var l=Quaternion.AngleAxis((side==0?1:-1)*angle,Vector3.up)*forward;
                    if(Vector3.Dot(nw,l)<0.15f) { threshold[side]=Mathf.Max(0.20f,angle/180f); break; }
                }
                var point=face.transform.TransformPoint(local); bool hit=collider.Raycast(new Ray(point+forward*0.001f,forward),out var result,0.30f);
                pixels[ix]=new Color(threshold[0],threshold[1],hit?1:0,1); if(!covered[ix]) {written++; if(hit) hairHits++; covered[ix]=true;}
            }
        }
        // Smooth threshold variations over a wider UV footprint; keep the hair mask intact.
        var blurred=(Color32[])pixels.Clone(); int[] weights={1,2,3,4,5,4,3,2,1};
        for(int y=0;y<Size;y++) for(int x=0;x<Size;x++) {
            int index=y*Size+x; if(!covered[index]) continue;
            int red=0,green=0,total=0;
            for(int dy=-4;dy<=4;dy++) for(int dx=-4;dx<=4;dx++) {
                int px=x+dx*4,py=y+dy*4; if(px<0||py<0||px>=Size||py>=Size) continue;
                int neighbor=py*Size+px; if(!covered[neighbor]) continue;
                int w=weights[dx+4]*weights[dy+4]; red+=pixels[neighbor].r*w; green+=pixels[neighbor].g*w; total+=w;
            }
            blurred[index].r=(byte)(red/total); blurred[index].g=(byte)(green/total);
        }
        pixels=blurred;
        Physics.queriesHitBackfaces=wasBackfaces; UnityEngine.Object.DestroyImmediate(colliderObject); AnimationMode.StopAnimationMode(); UnityEngine.Object.DestroyImmediate(root);
        var tex=new Texture2D(Size,Size,TextureFormat.RGBA32,false,true); tex.SetPixels32(pixels); tex.Apply(); File.WriteAllBytes(Output,tex.EncodeToPNG()); UnityEngine.Object.DestroyImmediate(tex);
        AssetDatabase.ImportAsset(Output,ImportAssetOptions.ForceUpdate); var importer=(TextureImporter)AssetImporter.GetAtPath(Output); importer.sRGBTexture=false; importer.mipmapEnabled=false; importer.wrapMode=TextureWrapMode.Clamp; importer.textureCompression=TextureImporterCompression.Uncompressed; importer.SaveAndReimport();
        Debug.Log("FACE SHADOW BAKE texels="+written+" hair="+hairHits+" source="+sourcePath+" output="+Output);
    }
}
