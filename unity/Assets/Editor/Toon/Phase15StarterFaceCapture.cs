using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;

// Uses the scene sun and the production orbit camera, sampled in EditMode.
public static class Phase15StarterFaceCapture
{
    private static readonly BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic;
    private static void Set(ThirdPersonCamera orbit,string field,object value) => typeof(ThirdPersonCamera).GetField(field,Flags).SetValue(orbit,value);
    private static void Save(Camera camera,string name)
    {
        var rt=new RenderTexture(1024,1024,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};
        camera.targetTexture=rt;camera.Render();camera.Render();RenderTexture.active=rt;
        var image=new Texture2D(1024,1024,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,1024,1024),0,0);image.Apply();
        string output=Environment.GetEnvironmentVariable("PHASE15_OUT") ?? "P:/Temp/celshade-ref/out/phase15"; Directory.CreateDirectory(output);File.WriteAllBytes(Path.Combine(output,name+".png"),image.EncodeToPNG());
        RenderTexture.active=null;camera.targetTexture=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(image);
    }
    public static void Capture()
    {
        EditorSceneManager.OpenScene("Assets/_Client/Scenes/StarterTown/StarterTown.unity",OpenSceneMode.Single);
        var clock=UnityEngine.Object.FindFirstObjectByType<DayNightController>();if(!clock)throw new Exception("DayNightController missing");clock.SetPreviewHour(12);clock.ApplyPreview();
        var sun=RenderSettings.sun;if(!sun)throw new Exception("scene sun missing");Debug.Log("PHASE15 SUN direction="+(-sun.transform.forward).ToString("F6")+" color="+sun.color+" intensity="+sun.intensity+" grade="+Shader.GetGlobalFloat("_ToonNightGrade"));
        var root=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        foreach(var b in root.GetComponentsInChildren<MonoBehaviour>(true))b.enabled=false;
        var animator=root.GetComponentInChildren<Animator>(true);var path=AssetDatabase.GUIDToAssetPath("3752ccb47c6e146498d7040afbc780c3");var clip=AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
        AnimationMode.StartAnimationMode();AnimationMode.BeginSampling();AnimationMode.SampleAnimationClip(animator.gameObject,clip,.7f);AnimationMode.EndSampling();
        var head=root.GetComponent<ToonFaceHeadDirection>();typeof(ToonFaceHeadDirection).GetMethod("OnEnable",Flags).Invoke(head,null);
        var go=new GameObject("Phase15 capture camera");var camera=go.AddComponent<Camera>();camera.farClipPlane=1000;camera.GetUniversalAdditionalCameraData().renderPostProcessing=true;var orbit=go.AddComponent<ThirdPersonCamera>();typeof(ThirdPersonCamera).GetMethod("Awake",Flags).Invoke(orbit,null);orbit.SetTarget(root.transform);
        try {
            bool extra=Environment.GetEnvironmentVariable("PHASE15_EXTRA") == "1";
            foreach(bool shade in extra ? new[]{false} : new[]{false,true}) foreach(int yaw in extra ? new[]{135} : new[]{0,30,45,90,135,180,270}) {
                var ground=shade?new Vector3(-38f,14.044f,33f):new Vector3(-30f,14.28f,33f);root.transform.SetPositionAndRotation(ground+Vector3.up,Quaternion.Euler(0,yaw,0));Physics.SyncTransforms();
                foreach(bool close in new[]{true,false}) {
                    var distance=close?1.5f:5f;camera.fieldOfView=close?35f:65f;Set(orbit,"distance",distance);Set(orbit,"currentDistance",distance);Set(orbit,"yaw",(float)((yaw+180)%360));Set(orbit,"pitch",0f);Set(orbit,"pivotInitialized",false);
                    typeof(ThirdPersonCamera).GetMethod("LateUpdate",Flags).Invoke(orbit,null);
                    Debug.Log("PHASE15 SHOT shade="+shade+" yaw="+yaw+" close="+close+" sun="+(-sun.transform.forward).ToString("F6")+" camera="+camera.transform.position+" root="+root.transform.position+" actualDistance="+typeof(ThirdPersonCamera).GetField("currentDistance",Flags).GetValue(orbit));
                    string shot=(shade?"shade_":"sun_")+yaw+(close?"_face":"_full");Save(camera,shot);
                    if(close) { var m=root.GetComponentsInChildren<Renderer>(true).SelectMany(r=>r.sharedMaterials).First(x=>x && x.name.StartsWith("UCSSU_Head_Character"));
                        var f=m.GetVector("_FaceHeadForward");var r=m.GetVector("_FaceHeadRight"); var d=-sun.transform.forward;float az=Mathf.Atan2(Vector3.Dot(d,new Vector3(r.x,r.y,r.z)),Vector3.Dot(d,new Vector3(f.x,f.y,f.z)))*Mathf.Rad2Deg;Debug.Log("PHASE15 ANGLE yaw="+yaw+" faceAz="+az+" forward="+f+" right="+r);
                        var hair=m.GetFloat("_FaceHairShadowStrength");m.SetFloat("_FaceHairShadowStrength",0);Save(camera,shot+"_nohair");m.SetFloat("_FaceHairShadowStrength",hair);
                        m.EnableKeyword("_TOON_DEBUG_BAND");Save(camera,shot+"_band");m.DisableKeyword("_TOON_DEBUG_BAND");
                    }
                }
            }
            foreach(var m in ShaderUtil.GetShaderMessages(Shader.Find("Custom/ToonLit")))Debug.Log("PHASE15 SHADER "+m.severity+" "+m.message);
        } finally { typeof(ToonFaceHeadDirection).GetMethod("OnDisable",Flags).Invoke(head,null);AnimationMode.StopAnimationMode();UnityEngine.Object.DestroyImmediate(go);UnityEngine.Object.DestroyImmediate(root); }
        CaptureNight();
    }
    public static void CaptureNight()
    {
        EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity",OpenSceneMode.Single);
        Shader.SetGlobalFloat("_ToonNightGrade",1f);
        var nightPlayer=GameObject.Find("Unity-Chan"); var nightCamera=Camera.main;
        var nightHead=nightPlayer.GetComponent<ToonFaceHeadDirection>();
        typeof(ToonFaceHeadDirection).GetMethod("OnEnable",Flags).Invoke(nightHead,null);
        Save(nightCamera,"night_lookdev");
        typeof(ToonFaceHeadDirection).GetMethod("OnDisable",Flags).Invoke(nightHead,null);
    }
}
