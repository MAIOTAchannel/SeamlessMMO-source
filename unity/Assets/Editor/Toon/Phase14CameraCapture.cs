using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;

public static class Phase14CameraCapture {
 public static void Capture() {
  EditorSceneManager.OpenScene("Assets/_Client/Scenes/StarterTown/StarterTown.unity",OpenSceneMode.Single);
  var clock=UnityEngine.Object.FindFirstObjectByType<DayNightController>(); if(clock) {clock.SetPreviewHour(12);clock.ApplyPreview();}
  var player=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
  foreach(var b in player.GetComponentsInChildren<MonoBehaviour>(true)) b.enabled=false;
  var hits=Physics.RaycastAll(new Vector3(-30,44,33),Vector3.down,80,~0,QueryTriggerInteraction.Ignore).Where(h=>h.normal.y>.7f).OrderBy(h=>Math.Abs(h.point.y-14.28f)).ToArray();
  if(hits.Length==0) throw new Exception("floor missing"); player.transform.SetPositionAndRotation(hits[0].point+Vector3.up,Quaternion.Euler(0,90,0));
  var animator=player.GetComponentInChildren<Animator>(true);var path=AssetDatabase.GUIDToAssetPath("3752ccb47c6e146498d7040afbc780c3");var clip=AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
  AnimationMode.StartAnimationMode();AnimationMode.BeginSampling();AnimationMode.SampleAnimationClip(animator.gameObject,clip,.7f);AnimationMode.EndSampling();
  var flags=BindingFlags.Instance|BindingFlags.NonPublic; var direction=player.GetComponent<ToonFaceHeadDirection>(); typeof(ToonFaceHeadDirection).GetMethod("OnEnable",flags).Invoke(direction,null);
  var go=new GameObject("Phase14 camera");var camera=go.AddComponent<Camera>();camera.fieldOfView=65;camera.farClipPlane=1000;camera.GetUniversalAdditionalCameraData().renderPostProcessing=true;var orbit=go.AddComponent<ThirdPersonCamera>();
  typeof(ThirdPersonCamera).GetMethod("Awake",flags).Invoke(orbit,null);typeof(ThirdPersonCamera).GetField("yaw",flags).SetValue(orbit,270f);orbit.SetTarget(player.transform); Physics.SyncTransforms();typeof(ThirdPersonCamera).GetMethod("LateUpdate",flags).Invoke(orbit,null);
  var pivot=(float)typeof(ThirdPersonCamera).GetField("pivotHeight",flags).GetValue(orbit);var distance=(float)typeof(ThirdPersonCamera).GetField("currentDistance",flags).GetValue(orbit);Debug.Log("PHASE14 CAMERA pivot="+pivot+" actualDistance="+distance+" camera="+camera.transform.position+" root="+player.transform.position);
  var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};camera.targetTexture=rt;camera.Render();camera.Render();RenderTexture.active=rt;var image=new Texture2D(1280,720,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,1280,720),0,0);image.Apply();Directory.CreateDirectory("P:/Temp/celshade-ref/out/phase14");File.WriteAllBytes("P:/Temp/celshade-ref/out/phase14/camera-"+Environment.GetEnvironmentVariable("PHASE14_CAMERA")+".png",image.EncodeToPNG());camera.targetTexture=null;RenderTexture.active=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(image);typeof(ToonFaceHeadDirection).GetMethod("OnDisable",flags).Invoke(direction,null);AnimationMode.StopAnimationMode();UnityEngine.Object.DestroyImmediate(go);
 }
}
