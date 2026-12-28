using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public static class ToonFaceLightStudy
{
 static void Save(Camera camera,string path) {
  var rt=new RenderTexture(720,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};camera.targetTexture=rt;camera.Render();camera.Render();RenderTexture.active=rt;
  var image=new Texture2D(720,720,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,720,720),0,0);image.Apply();string output=Environment.GetEnvironmentVariable("TOON_FACE_OUTPUT") ?? "P:/Temp/celshade-ref/out/phase8";Directory.CreateDirectory(output);File.WriteAllBytes(Path.Combine(output,path+".png"),image.EncodeToPNG());
  RenderTexture.active=null;camera.targetTexture=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(image);
 }
 public static void Capture() {
  EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
  RenderSettings.ambientMode=AmbientMode.Flat;RenderSettings.ambientLight=new Color(0.30f,0.30f,0.30f);RenderSettings.fog=false;
  var player=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
  foreach(var b in player.GetComponentsInChildren<MonoBehaviour>(true))b.enabled=false;
  var animator=player.GetComponentInChildren<Animator>(true);
  string path=AssetDatabase.GUIDToAssetPath("3752ccb47c6e146498d7040afbc780c3");var clip=AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
  AnimationMode.StartAnimationMode();AnimationMode.BeginSampling();AnimationMode.SampleAnimationClip(animator.gameObject,clip,0.7f);AnimationMode.EndSampling();
  var head=animator.GetBoneTransform(HumanBodyBones.Head);var center=head.position+Vector3.up*0.08f;
  Vector3 forward=Vector3.ProjectOnPlane(player.transform.forward,Vector3.up).normalized;
  var camera=new GameObject("Face study camera").AddComponent<Camera>();camera.fieldOfView=27;camera.clearFlags=CameraClearFlags.SolidColor;camera.backgroundColor=new Color(0.18f,0.18f,0.18f);camera.transform.position=center+forward*1.15f;camera.transform.LookAt(center);camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
  var sun=new GameObject("Face study key").AddComponent<Light>();sun.type=LightType.Directional;sun.intensity=1;sun.shadows=LightShadows.None;RenderSettings.sun=sun;Shader.SetGlobalFloat("_ToonNightGrade",0);
  var renderers=player.GetComponentsInChildren<Renderer>(true); foreach(var rr in renderers) Debug.Log("FACE GEO " + rr.name + " " + rr.GetType().Name + " materials=" + string.Join(",", rr.sharedMaterials.Select(m => m ? m.name : "null")) + " bounds=" + rr.bounds); var face=renderers.First(r=>r.sharedMaterials.Any(m=>m && m.name=="UCSSU_Head_Character"));var originals=face.sharedMaterials;
  foreach(var before in new[]{true,false}) {
   face.sharedMaterials=originals.Select(m=>{if(!m || m.name!="UCSSU_Head_Character")return m;var x=new Material(m);if(before){x.SetFloat("_FaceNormalBlend",1);x.SetFloat("_FaceLightBias",0.82f); x.SetFloat("_FaceShadowEnable",0);} else { x.SetTexture("_FaceShadowMap",AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/_zProject/LookDev/FaceShadowMap.png")); x.SetFloat("_FaceShadowEnable",1); x.SetFloat("_FaceShadowSoftness",0.22f); x.SetFloat("_FaceShadowFloor",0.6f); }return x;}).ToArray();
   for(int angle=0;angle<6;angle++) {
    float degrees=new[]{0f,45f,90f,125f,0f,-45f}[angle];var direction=Quaternion.AngleAxis(degrees,Vector3.up)*forward;direction=angle==4 ? Vector3.up : (direction+Vector3.up*0.25f).normalized;sun.transform.rotation=Quaternion.LookRotation(-direction,angle==4?forward:Vector3.up);
    Save(camera,(before?"before_":"after_")+angle); if(!before && (angle==1 || angle==5)) { foreach(var m in face.sharedMaterials) if(m) m.SetFloat("_FaceHairShadowStrength",0); Save(camera,"after_"+angle+"_hair_off"); foreach(var m in face.sharedMaterials) if(m) m.SetFloat("_FaceHairShadowStrength",0.3f); } var saved=renderers.Select(r=>r.sharedMaterials).ToArray(); var black=new Material(Shader.Find("Universal Render Pipeline/Unlit")); black.SetColor("_BaseColor",Color.black); foreach(var r in renderers) if(r!=face) r.sharedMaterials=r.sharedMaterials.Select(m=>black).ToArray(); foreach(var m in face.sharedMaterials) if(m) m.EnableKeyword("_TOON_DEBUG_BAND"); Save(camera,(before?"before_band_":"after_band_")+angle); foreach(var m in face.sharedMaterials) if(m) m.DisableKeyword("_TOON_DEBUG_BAND"); for(int ri=0;ri<renderers.Length;ri++) renderers[ri].sharedMaterials=saved[ri]; UnityEngine.Object.DestroyImmediate(black);
   }
  }
  face.sharedMaterials=originals;AnimationMode.StopAnimationMode();
  Debug.Log("FACE STUDY head="+head.position+" forward="+forward+" camera="+camera.transform.position+" shaderMessages="+ShaderUtil.GetShaderMessages(Shader.Find("Custom/ToonLit")).Length);
 }
}






