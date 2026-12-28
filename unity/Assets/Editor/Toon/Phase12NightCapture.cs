using System.IO;
using System.Reflection;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class Phase12NightCapture
{
    public static void Capture()
    {
        EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity",OpenSceneMode.Single);
        var player=GameObject.Find("Unity-Chan"); var camera=Camera.main;
        if(!player || !camera) throw new System.Exception("LookDev player or camera missing");
        var component=player.GetComponent<ToonFaceHeadDirection>();
        var flags=BindingFlags.Instance|BindingFlags.NonPublic;
        if(!component) throw new System.Exception("face head component missing");
        typeof(ToonFaceHeadDirection).GetMethod("OnEnable",flags).Invoke(component,null);
        var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};
        camera.targetTexture=rt; camera.Render();camera.Render();RenderTexture.active=rt;
        var image=new Texture2D(1280,720,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,1280,720),0,0);image.Apply();
        Directory.CreateDirectory("P:/Temp/celshade-ref/out/phase12");
        File.WriteAllBytes("P:/Temp/celshade-ref/out/phase12/night_after.png",image.EncodeToPNG());
        camera.targetTexture=null;RenderTexture.active=null;rt.Release();Object.DestroyImmediate(rt);Object.DestroyImmediate(image);
        typeof(ToonFaceHeadDirection).GetMethod("OnDisable",flags).Invoke(component,null);
    }
}
