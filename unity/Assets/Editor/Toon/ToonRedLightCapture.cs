using System.IO;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;
public static class ToonRedLightCapture
{
    public static void Run()
    {
        EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity",OpenSceneMode.Single);
        var grade=Object.FindFirstObjectByType<ToonNightGradeVolume>(); if(grade) grade.enabled=false;
        foreach(var light in Object.FindObjectsByType<Light>(FindObjectsSortMode.None)) light.enabled=false;
        var player=GameObject.Find("Unity-Chan"); foreach(var t in player.GetComponentsInChildren<Transform>(true)) t.gameObject.layer=30;
        var camera=Camera.main; camera.cullingMask=1<<30; camera.clearFlags=CameraClearFlags.SolidColor; camera.backgroundColor=Color.black; camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
        var head=player.GetComponentInChildren<Animator>().GetBoneTransform(HumanBodyBones.Head);
        var go=new GameObject("Red point test"); var red=go.AddComponent<Light>(); red.type=LightType.Point; red.color=Color.red; red.intensity=12; red.range=4; red.cullingMask=1<<30;
        go.transform.position=head.position-camera.transform.forward*0.8f; Shader.SetGlobalFloat("_ToonDebugMode",1);
        red.enabled=false; Capture(camera,"red-point-off.png"); red.enabled=true; Capture(camera,"red-point-on.png");
        Shader.SetGlobalFloat("_ToonDebugMode",0);
    }
    static void Capture(Camera camera,string file)
    {
        var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR); camera.targetTexture=rt; camera.Render(); camera.Render(); RenderTexture.active=rt;
        var tex=new Texture2D(1280,720,TextureFormat.RGB24,false); tex.ReadPixels(new Rect(0,0,1280,720),0,0); tex.Apply(); File.WriteAllBytes("P:/Temp/celshade-ref/out/phase3/"+file,tex.EncodeToPNG());
        camera.targetTexture=null; RenderTexture.active=null; rt.Release(); Object.DestroyImmediate(rt); Object.DestroyImmediate(tex);
    }
}
