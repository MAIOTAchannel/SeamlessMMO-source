using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class Phase7SceneInstall
{
    public static void CaptureAll() { Phase6CharacterCapture.Run(); Run(); }
    private static void InstallLedMask()
    {
        const string path="Assets/_zProject/Materials/ConvertedToon/ToonHoodieLedMask.asset";
        var texture=AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        if(!texture) {
            var prefab=AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
            SkinnedMeshRenderer led=null; foreach(var renderer in prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true)) if(renderer.name=="ParkerLED")led=renderer;
            if(!led || !led.sharedMesh)throw new Exception("Hood LED mesh missing");
            var uv=led.sharedMesh.uv;var triangles=led.sharedMesh.GetIndices(0);float largest=-1;Vector2 center=Vector2.zero;
            for(int i=0;i+2<triangles.Length;i+=3) {
                var a=uv[triangles[i]];var b=uv[triangles[i+1]];var c=uv[triangles[i+2]];
                float area=Mathf.Abs((b.x-a.x)*(c.y-a.y)-(b.y-a.y)*(c.x-a.x));
                if(area>largest){largest=area;center=(a+b+c)/3f;}
            }
            texture=new Texture2D(256,256,TextureFormat.RGBA32,false,true){name="Toon hoodie LED mask",wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear};
            var pixels=new Color[256*256];for(int y=0;y<256;y++)for(int x=0;x<256;x++) {
                float d=Vector2.Distance(new Vector2((x+0.5f)/256f,(y+0.5f)/256f),center);
                float value=1f-Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(0.012f,0.022f,d));pixels[y*256+x]=new Color(value,value,value,1);
            }
            texture.SetPixels(pixels);texture.Apply();AssetDatabase.CreateAsset(texture,path);Debug.Log("PHASE7 LED MASK UV="+center);
        }
        var material=AssetDatabase.LoadAssetAtPath<Material>("Assets/_zProject/Materials/ConvertedToon/UCSSU_HoodieLED_Character.mat");
        if(material.GetTexture("_EmissionMap")!=texture){material.SetTexture("_EmissionMap",texture);EditorUtility.SetDirty(material);AssetDatabase.SaveAssets();}
    }
    public static void Run()
    {
        InstallLedMask();
        var scene=EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity",OpenSceneMode.Single);
        var player=GameObject.Find("Unity-Chan");if(!player)throw new Exception("LookDev player missing");
        foreach(var renderer in player.GetComponentsInChildren<Renderer>(true)){renderer.shadowCastingMode=ShadowCastingMode.Off;renderer.receiveShadows=true;}
        var blob=player.GetComponent<ToonBlobShadow>() ?? player.AddComponent<ToonBlobShadow>();
        var serialized=new SerializedObject(blob);serialized.FindProperty("shadowMaterial").objectReferenceValue=AssetDatabase.LoadAssetAtPath<Material>("Assets/_zProject/Materials/ToonBlobShadow.mat");serialized.FindProperty("groundLayers").intValue=1;serialized.ApplyModifiedPropertiesWithoutUndo();
        var road=GameObject.Find("Road");if(road && !road.GetComponent<Collider>())road.AddComponent<BoxCollider>();
        EditorSceneManager.MarkSceneDirty(scene);if(!EditorSceneManager.SaveScene(scene))throw new Exception("LookDev save failed");
        var camera=Camera.main;var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};camera.targetTexture=rt;camera.Render();camera.Render();camera.Render();RenderTexture.active=rt;
        var image=new Texture2D(1280,720,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,1280,720),0,0);image.Apply();Directory.CreateDirectory("P:/Temp/celshade-ref/out/phase7");File.WriteAllBytes("P:/Temp/celshade-ref/out/phase7/night_after.png",image.EncodeToPNG());
        RenderTexture.active=null;camera.targetTexture=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(image);
        Phase6NeutralInstall.Apply();
        var prefab=AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        foreach(var r in prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true)) for(int i=0;i<r.sharedMaterials.Length;i++) {
            var m=r.sharedMaterials[i];if(!m || !m.name.Contains("LED"))continue;
            var mesh=r.sharedMesh;if(!mesh || i>=mesh.subMeshCount)continue;
            var uv=mesh.uv;var indices=mesh.GetIndices(i);var min=new Vector2(float.PositiveInfinity,float.PositiveInfinity);var max=new Vector2(float.NegativeInfinity,float.NegativeInfinity);
            foreach(int index in indices)if(index<uv.Length){min=Vector2.Min(min,uv[index]);max=Vector2.Max(max,uv[index]);}
            Debug.Log("PHASE7 LED UV "+r.name+" mat="+m.name+" tris="+indices.Length/3+" uv="+min.ToString("F3")+".."+max.ToString("F3"));
        }
        Debug.Log("PHASE7 SCENES SAVED");
    }
}
