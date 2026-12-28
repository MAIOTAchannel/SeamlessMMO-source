using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public static class Phase13FaceCapture {
 public static void Capture() {
  EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
  RenderSettings.ambientMode=AmbientMode.Flat; RenderSettings.ambientLight=new Color(.3f,.3f,.3f); RenderSettings.fog=false;
  var root=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
  foreach(var b in root.GetComponentsInChildren<MonoBehaviour>(true)) b.enabled=false;
  var animator=root.GetComponentInChildren<Animator>(true);
  var clip=AssetDatabase.LoadAllAssetsAtPath("Assets/_Shared/ThirdParty/StandardAssetsCharacters/Animations/Idle.fbx").OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
  AnimationMode.StartAnimationMode(); AnimationMode.BeginSampling(); AnimationMode.SampleAnimationClip(animator.gameObject,clip,.7f); AnimationMode.EndSampling();
  var head=animator.GetBoneTransform(HumanBodyBones.Head); var direction=root.GetComponent<ToonFaceHeadDirection>();
  var flags=BindingFlags.Instance|BindingFlags.NonPublic; typeof(ToonFaceHeadDirection).GetMethod("OnEnable",flags).Invoke(direction,null);
  var forward=Vector3.ProjectOnPlane(root.transform.forward,Vector3.up).normalized; var center=head.position+Vector3.up*.08f;
  var camera=new GameObject("Face camera").AddComponent<Camera>(); camera.fieldOfView=27; camera.clearFlags=CameraClearFlags.SolidColor; camera.backgroundColor=new Color(.18f,.18f,.18f); camera.transform.position=center+forward*1.15f; camera.transform.LookAt(center); camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
  var sun=new GameObject("Face light").AddComponent<Light>(); sun.type=LightType.Directional; sun.intensity=1; sun.shadows=LightShadows.None; RenderSettings.sun=sun; Shader.SetGlobalFloat("_ToonNightGrade",0);
  string output=Environment.GetEnvironmentVariable("PHASE13_FACE_OUT"); Directory.CreateDirectory(output);
  foreach(int angle in new[]{0,45,90,125,-45}) {
   var light=(Quaternion.AngleAxis(angle,Vector3.up)*forward+Vector3.up*.25f).normalized; sun.transform.rotation=Quaternion.LookRotation(-light,Vector3.up);
   var rt=new RenderTexture(720,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4}; camera.targetTexture=rt; camera.Render(); camera.Render(); RenderTexture.active=rt;
   var image=new Texture2D(720,720,TextureFormat.RGB24,false); image.ReadPixels(new Rect(0,0,720,720),0,0); image.Apply(); File.WriteAllBytes(Path.Combine(output,"face_"+angle+".png"),image.EncodeToPNG());
   camera.targetTexture=null; RenderTexture.active=null; rt.Release(); UnityEngine.Object.DestroyImmediate(rt); UnityEngine.Object.DestroyImmediate(image);
  }
  foreach(var m in ShaderUtil.GetShaderMessages(Shader.Find("Custom/ToonLit"))) Debug.Log("PHASE13 SHADER "+m.severity+" "+m.message);
  typeof(ToonFaceHeadDirection).GetMethod("OnDisable",flags).Invoke(direction,null); AnimationMode.StopAnimationMode();
 }
}
