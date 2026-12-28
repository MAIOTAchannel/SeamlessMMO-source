using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;
public static class ToonDayComparison
{
    public static void Run()
    {
        var scene=EditorSceneManager.OpenScene("Assets/_Client/Scenes/StarterTown/StarterTown.unity",OpenSceneMode.Single);
        var clock=UnityEngine.Object.FindFirstObjectByType<DayNightController>(); if(clock) { clock.SetPreviewHour(12); clock.ApplyPreview(); }
        var spawn=UnityEngine.Object.FindFirstObjectByType<PlayerSpawnPoint>(); if(!spawn) throw new InvalidOperationException("Spawn missing");
        var pos=spawn.transform.position;
        var player=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        var enemy=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Enemy01.prefab"));
        player.transform.position=pos+new Vector3(-0.7f,0,0); player.transform.rotation=Quaternion.Euler(0,180,0); enemy.transform.position=pos+new Vector3(0.7f,0,0);
        foreach(var behaviour in player.GetComponentsInChildren<MonoBehaviour>(true)) if(behaviour.GetType().Name!="ToonFaceAnchor") behaviour.enabled=false;
        foreach(var behaviour in enemy.GetComponentsInChildren<MonoBehaviour>(true)) behaviour.enabled=false;
        var camGo=new GameObject("Day Comparison Camera"); var camera=camGo.AddComponent<Camera>(); camera.allowHDR=true; camera.fieldOfView=40; camera.farClipPlane=1000;
        camGo.transform.position=pos+new Vector3(0,1.7f,-3.5f); camGo.transform.LookAt(pos+new Vector3(0,1,0)); camera.GetUniversalAdditionalCameraData().renderPostProcessing=true;
        var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR); camera.targetTexture=rt; camera.Render(); camera.Render(); RenderTexture.active=rt;
        var tex=new Texture2D(1280,720,TextureFormat.RGB24,false); tex.ReadPixels(new Rect(0,0,1280,720),0,0); tex.Apply();
        string name=Environment.GetEnvironmentVariable("TOON_DAY_CAPTURE") ?? "day-after.png"; File.WriteAllBytes("P:/Temp/celshade-ref/out/phase3/"+name,tex.EncodeToPNG());
        Debug.Log("DAY COMPARE "+name+" player="+player.transform.position+" enemy="+enemy.transform.position);
        camera.targetTexture=null; RenderTexture.active=null; rt.Release(); UnityEngine.Object.DestroyImmediate(rt); UnityEngine.Object.DestroyImmediate(tex);
    }
}
