using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class Phase6NightCapture
{
    public static void CaptureAndBuild()
    {
        const string source="Assets/_zProject/LookDev/ToonLookDev.unity";
        const string temporary="Assets/_zProject/LookDev/Phase6GpuTemporary.unity";
        if (File.Exists(temporary)) throw new InvalidOperationException("Temporary benchmark scene already exists; refusing to overwrite it.");
        var scene=EditorSceneManager.OpenScene(source,OpenSceneMode.Single);
        var player=GameObject.Find("Unity-Chan");
        if (!player) throw new InvalidOperationException("LookDev character missing");
        foreach(var renderer in player.GetComponentsInChildren<Renderer>(true)) { renderer.shadowCastingMode=ShadowCastingMode.Off; renderer.receiveShadows=true; }
        var blob=player.GetComponent<ToonBlobShadow>() ?? player.AddComponent<ToonBlobShadow>();
        var serialized=new SerializedObject(blob);serialized.FindProperty("shadowMaterial").objectReferenceValue=AssetDatabase.LoadAssetAtPath<Material>("Assets/_zProject/Materials/ToonBlobShadow.mat");serialized.ApplyModifiedPropertiesWithoutUndo();
        var camera=Camera.main;if(!camera)throw new InvalidOperationException("LookDev camera missing");
        var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};
        camera.targetTexture=rt;camera.Render();camera.Render();camera.Render();RenderTexture.active=rt;
        var image=new Texture2D(1280,720,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,1280,720),0,0);image.Apply();
        Directory.CreateDirectory("P:/Temp/celshade-ref/out/phase6/iter8");File.WriteAllBytes("P:/Temp/celshade-ref/out/phase6/iter8/night_after.png",image.EncodeToPNG());
        RenderTexture.active=null;camera.targetTexture=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(image);
        if(!EditorSceneManager.SaveScene(scene,temporary,true))throw new InvalidOperationException("Failed to create temporary benchmark scene");
        try { Environment.SetEnvironmentVariable("TOON_GPU_SCENE",temporary); ToonGpuBenchmarkBuild.Build(); }
        finally { Environment.SetEnvironmentVariable("TOON_GPU_SCENE",null); AssetDatabase.DeleteAsset(temporary); }
    }
}
