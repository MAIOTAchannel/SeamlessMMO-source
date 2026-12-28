using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class Phase8NightCapture {
 public static void Capture() {
  EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity",OpenSceneMode.Single);
  var character=GameObject.Find("Unity-Chan"); var camera=Camera.main;
  if(!character || !camera) throw new Exception("LookDev player or camera missing");
  string output=Environment.GetEnvironmentVariable("TOON_FACE_OUTPUT") ?? "P:/Temp/celshade-ref/out/phase8";
  Directory.CreateDirectory(output);
  foreach(bool before in new[]{true,false}) {
   foreach(var r in character.GetComponentsInChildren<Renderer>(true)) {
    var mats=r.sharedMaterials;
    for(int i=0;i<mats.Length;i++) if(mats[i] && mats[i].name.StartsWith("UCSSU_Head_Character")) { mats[i]=new Material(mats[i]); mats[i].SetFloat("_FaceShadowEnable",before?0:1); }
    r.sharedMaterials=mats;
   }
   var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4}; camera.targetTexture=rt; camera.Render(); camera.Render(); RenderTexture.active=rt;
   var image=new Texture2D(1280,720,TextureFormat.RGB24,false); image.ReadPixels(new Rect(0,0,1280,720),0,0);image.Apply();
   File.WriteAllBytes(Path.Combine(output,"night_"+(before?"before":"after")+".png"),image.EncodeToPNG()); camera.targetTexture=null;RenderTexture.active=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(image);
  }
  foreach(var msg in ShaderUtil.GetShaderMessages(Shader.Find("Custom/ToonLit"))) Debug.Log("PHASE8 SHADER "+msg.severity+" "+msg.message);
 }
}
