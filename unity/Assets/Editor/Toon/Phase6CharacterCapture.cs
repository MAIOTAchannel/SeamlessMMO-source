using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public static class Phase6CharacterCapture {
 static string Out => "P:/Temp/celshade-ref/out/phase6/"+(Environment.GetEnvironmentVariable("PHASE6_ITER") ?? "iter3")+"/";
 static void Save(Camera c,string name) {
  var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR); c.targetTexture=rt; c.Render();c.Render(); RenderTexture.active=rt;
  var img=new Texture2D(1280,720,TextureFormat.RGB24,false); img.ReadPixels(new Rect(0,0,1280,720),0,0);img.Apply();Directory.CreateDirectory(Out);File.WriteAllBytes(Out+name+".png",img.EncodeToPNG());
  c.targetTexture=null;RenderTexture.active=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(img);
 }
 static void RefreshBlob(GameObject player, bool initialize) {
  var blob=player.GetComponent<ToonBlobShadow>();if(!blob)return;
  foreach(var c in player.GetComponentsInChildren<Collider>(true))c.enabled=true;
  Physics.SyncTransforms();
  var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
  if(initialize)typeof(ToonBlobShadow).GetMethod("OnEnable",flags).Invoke(blob,null);
  typeof(ToonBlobShadow).GetMethod("LateUpdate",flags).Invoke(blob,null);
 }
 static Vector3 Floor(float x,float z,float expected) {
  var hits=Physics.RaycastAll(new Vector3(x,expected+30,z),Vector3.down,80,~0,QueryTriggerInteraction.Ignore);
  var candidates=hits.Where(h=>h.normal.y>0.7f).OrderBy(h=>Math.Abs(h.point.y-expected)).ToArray();
  return candidates.Length==0 ? new Vector3(x,float.NaN,z):candidates[0].point;
 }
 static void Configure(Camera c,GameObject player,Vector3 floor) {
  player.transform.SetPositionAndRotation(floor+Vector3.up,Quaternion.Euler(0,90,0));
  var pivot=player.transform.position-Vector3.up*0.15f; var rot=Quaternion.Euler(20,270,0);
  c.transform.SetPositionAndRotation(pivot+rot*new Vector3(0,0,-2.3f),rot);
 }
 public static void Run() {
  bool baseline=Environment.GetEnvironmentVariable("PHASE6_BASELINE")=="1";
  string scenePath=baseline?"Assets/_zProject/LookDev/Phase6BaselineStarter.unity":"Assets/_Client/Scenes/StarterTown/StarterTown.unity";
  if(baseline && !File.Exists(scenePath))throw new InvalidOperationException("Baseline capture requires the temporary 38402858 scene, materials, and renamed shader; see the phase6 report.");
  EditorSceneManager.OpenScene(scenePath,OpenSceneMode.Single);
  var clock=UnityEngine.Object.FindFirstObjectByType<DayNightController>();if(clock){clock.SetPreviewHour(12);clock.ApplyPreview();}
  var spawn=UnityEngine.Object.FindFirstObjectByType<PlayerSpawnPoint>().transform.position;
  var player=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
  foreach(var b in player.GetComponentsInChildren<MonoBehaviour>(true))b.enabled=false;foreach(var c in player.GetComponentsInChildren<Collider>(true))c.enabled=false;
  var anim=player.GetComponentInChildren<Animator>(true);var path=AssetDatabase.GUIDToAssetPath("3752ccb47c6e146498d7040afbc780c3");
  var clip=AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
  AnimationMode.StartAnimationMode();AnimationMode.BeginSampling();AnimationMode.SampleAnimationClip(anim.gameObject,clip,0.7f);AnimationMode.EndSampling();
  if(Environment.GetEnvironmentVariable("PHASE12_HEAD") == "1") { var direction=player.GetComponent<ToonFaceHeadDirection>(); typeof(ToonFaceHeadDirection).GetMethod("OnEnable",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(direction,null); }
  if(baseline){var old=Shader.Find("Hidden/Phase6BaselineToonLit");if(!old)throw new Exception("baseline shader missing"); foreach(var r in player.GetComponentsInChildren<Renderer>(true)){var mats=r.sharedMaterials;for(int j=0;j<mats.Length;j++)if(mats[j] && mats[j].shader.name=="Custom/ToonLit"){mats[j]=new Material(mats[j]);mats[j].shader=old;}r.sharedMaterials=mats;}}
  if(Environment.GetEnvironmentVariable("PHASE8_FACE_BEFORE")=="1") foreach(var r in player.GetComponentsInChildren<Renderer>(true)) { var mats=r.sharedMaterials; for(int i=0;i<mats.Length;i++) if(mats[i] && mats[i].name=="UCSSU_Head_Character") { mats[i]=new Material(mats[i]); mats[i].SetFloat("_FaceShadowEnable",0); } r.sharedMaterials=mats; }
  var cam=new GameObject("Phase6 capture camera").AddComponent<Camera>();cam.fieldOfView=65;cam.farClipPlane=1000;cam.allowHDR=true;var data=cam.GetUniversalAdditionalCameraData();data.renderPostProcessing=true;
  var sun=RenderSettings.sun;var lit=Floor(-30,33,spawn.y);if(float.IsNaN(lit.y))throw new Exception("sunlit ground missing");
  var shadeCandidates=new List<Vector3>();for(float x=-44;x<=-24;x+=0.5f)for(float z=24;z<=44;z+=0.5f){var p=Floor(x,z,spawn.y);if(float.IsNaN(p.y))continue; if(Physics.Raycast(p+Vector3.up*1.2f,-sun.transform.forward,20,~0,QueryTriggerInteraction.Ignore)) {var target=p+Vector3.up*0.85f; var cameraPosition=target+Quaternion.Euler(20,270,0)*new Vector3(0,0,-2.3f); if(!Physics.Linecast(target,cameraPosition,~0,QueryTriggerInteraction.Ignore) && !Physics.Linecast(p+Vector3.up*1.6f,cameraPosition,~0,QueryTriggerInteraction.Ignore))shadeCandidates.Add(p);}}
  if(shadeCandidates.Count==0)throw new Exception("Could not find shaded ground with collider");var shade=shadeCandidates.OrderBy(p=>(p-lit).sqrMagnitude).First();
  Debug.Log("PHASE6 CAMERA baseline="+baseline+" lit="+lit.ToString("F3")+" shade="+shade.ToString("F3")+" candidates="+shadeCandidates.Count+" pivot=root-0.15 distance=2.3 fov=65 pitch=20 yaw=270");
  Configure(cam,player,lit); Save(cam,baseline?"sun_before":"sun_after");
  if(!baseline) {
   var vol=new GameObject("Phase6 temporary tonemap").AddComponent<Volume>();vol.isGlobal=true;vol.priority=1000;var prof=ScriptableObject.CreateInstance<VolumeProfile>();vol.sharedProfile=prof;var tone=prof.Add<Tonemapping>(true);
   tone.mode.Override(TonemappingMode.Neutral);Save(cam,"neutral");tone.mode.Override(TonemappingMode.ACES);Save(cam,"aces");UnityEngine.Object.DestroyImmediate(vol.gameObject);UnityEngine.Object.DestroyImmediate(prof);
   var rs=player.GetComponentsInChildren<Renderer>(true);var active=rs.Select(r=>r.enabled).ToArray();for(int i=0;i<rs.Length;i++)rs[i].enabled=false;Save(cam,"no_character");for(int i=0;i<rs.Length;i++)rs[i].enabled=active[i];
   var transforms=player.GetComponentsInChildren<Transform>(true);var layers=transforms.Select(t=>t.gameObject.layer).ToArray();foreach(var t in transforms)t.gameObject.layer=30;
   var lights=UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None);var lightLayers=lights.Select(l=>l.gameObject.layer).ToArray();foreach(var light in lights)light.gameObject.layer=30; var orig=rs.Select(r=>r.sharedMaterials).ToArray();int cm=cam.cullingMask;var cf=cam.clearFlags;var bg=cam.backgroundColor;bool pp=data.renderPostProcessing;cam.cullingMask=1<<30;cam.clearFlags=CameraClearFlags.SolidColor;cam.backgroundColor=Color.black;data.renderPostProcessing=false;
   var white=new Material(Shader.Find("Universal Render Pipeline/Unlit"));white.SetColor("_BaseColor",Color.white);
   for(int i=0;i<rs.Length;i++)rs[i].sharedMaterials=orig[i].Select(m=>white).ToArray();Save(cam,"mask");cam.cullingMask=cm;cam.clearFlags=cf;cam.backgroundColor=bg;for(int i=0;i<lights.Length;i++)lights[i].gameObject.layer=lightLayers[i];
   for(int i=0;i<rs.Length;i++)rs[i].sharedMaterials=orig[i].Select(m=>{if(!m)return null;var clone=new Material(m);if(m.shader.name=="Custom/ToonLit"){clone.EnableKeyword("_TOON_DEBUG_BAND");clone.SetFloat("_OutlineWidth",0);}return clone;}).ToArray();Save(cam,"bands");
   for(int i=0;i<rs.Length;i++)rs[i].sharedMaterials=orig[i];for(int i=0;i<lights.Length;i++)lights[i].gameObject.layer=lightLayers[i];for(int i=0;i<transforms.Length;i++)transforms[i].gameObject.layer=layers[i];cam.cullingMask=cm;cam.clearFlags=cf;cam.backgroundColor=bg;data.renderPostProcessing=pp;
  }
  if(!baseline){RefreshBlob(player,true);Save(cam,"sun_after");}
  Configure(cam,player,shade);if(!baseline)RefreshBlob(player,false);Save(cam,baseline?"shade_before":"shade_after");var shader=Shader.Find(baseline?"Hidden/Phase6BaselineToonLit":"Custom/ToonLit");var messages=ShaderUtil.GetShaderMessages(shader);foreach(var message in messages)Debug.Log("PHASE6 SHADER "+message.severity+" "+message.message);Debug.Log("PHASE6 SHADER count="+messages.Length);AnimationMode.StopAnimationMode();if(Environment.GetEnvironmentVariable("PHASE12_HEAD")=="1") typeof(ToonFaceHeadDirection).GetMethod("OnDisable",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(player.GetComponent<ToonFaceHeadDirection>(),null);
 }
}
