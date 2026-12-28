using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// Isolate the actual fragment debug-band path on a fixed UV quad: geometry, camera,
// rasterization, textures and all material values remain fixed across comparisons.
public static class ToonFaceBasisInvariantStudy
{
    static readonly string Output="P:/Temp/celshade-ref/out/phase11";
    static Camera camera;
    static Light sun;
    static Material face;
    static int mismatchCases;
    static Color32[] Render(string name,Vector3 light,Vector3 forward,Vector3 right,bool useHead)
    {
        sun.transform.rotation=Quaternion.LookRotation(-light,Vector3.up);
        face.SetVector("_FaceHeadForward",new Vector4(forward.x,forward.y,forward.z,useHead?1:0));
        face.SetVector("_FaceHeadRight",new Vector4(right.x,right.y,right.z,useHead?1:0));
        var rt=new RenderTexture(512,512,24,RenderTextureFormat.ARGB32){antiAliasing=1};
        camera.targetTexture=rt;camera.Render();camera.Render();RenderTexture.active=rt;
        var image=new Texture2D(512,512,TextureFormat.RGB24,false,true);image.ReadPixels(new Rect(0,0,512,512),0,0);image.Apply();
        var pixels=image.GetPixels32();File.WriteAllBytes(Path.Combine(Output,name+".png"),image.EncodeToPNG());
        camera.targetTexture=null;RenderTexture.active=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(image);
        return pixels;
    }
    static void Compare(string label,Color32[] a,Color32[] b)
    {
        int different=0,large=0;float sum=0;int peak=0;
        for(int i=0;i<a.Length;i++) {
            int d=Mathf.Max(Mathf.Abs(a[i].r-b[i].r),Mathf.Abs(a[i].g-b[i].g),Mathf.Abs(a[i].b-b[i].b));
            if(d>0) different++; if(d>3) large++;sum+=d;peak=Mathf.Max(peak,d);
        }
        if(different>0)mismatchCases++;
        Debug.Log("BASIS COMPARE "+label+" pixels="+a.Length+" different="+different+" above3="+large+" max="+peak+" mean="+(sum/a.Length).ToString("F6"));
    }
    public static void Capture()
    {
        Directory.CreateDirectory(Output);EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        var player=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        Vector3 rawForward=default,rawRight=default,bindForward=default,bindRight=default;
        var component=player.GetComponent<ToonFaceHeadDirection>();
        try {
        foreach(var b in player.GetComponentsInChildren<MonoBehaviour>(true))b.enabled=false;
        var animator=player.GetComponentInChildren<Animator>(true);var head=animator.GetBoneTransform(HumanBodyBones.Head);
        var faceRenderer=player.GetComponentsInChildren<SkinnedMeshRenderer>(true).First(r=>r.name=="Head_Def");
        Debug.Log("BASIS BIND headF="+head.forward.ToString("F6")+" headR="+head.right.ToString("F6")+" headU="+head.up.ToString("F6")+" rendererF="+faceRenderer.transform.forward.ToString("F6")+" rendererR="+faceRenderer.transform.right.ToString("F6")+" rendererU="+faceRenderer.transform.up.ToString("F6"));
        rawForward=head.forward; rawRight=head.right;
        typeof(ToonFaceHeadDirection).GetMethod("OnEnable",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(component,null);
        var owned=faceRenderer.sharedMaterials.First(m=>m && m.name.Contains("(head direction)"));
        bindForward=owned.GetVector("_FaceHeadForward"); bindRight=owned.GetVector("_FaceHeadRight");
        Debug.Log("BASIS CALIBRATED headF="+bindForward.ToString("F6")+" headR="+bindRight.ToString("F6"));
        var clip=AssetDatabase.LoadAllAssetsAtPath("Assets/_Shared/ThirdParty/StandardAssetsCharacters/Animations/Idle.fbx").OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
        AnimationMode.StartAnimationMode();AnimationMode.BeginSampling();AnimationMode.SampleAnimationClip(animator.gameObject,clip,.7f);AnimationMode.EndSampling();
        Debug.Log("BASIS IDLE headF="+head.forward.ToString("F6")+" headR="+head.right.ToString("F6")+" headU="+head.up.ToString("F6")+" rendererF="+faceRenderer.transform.forward.ToString("F6")+" rendererR="+faceRenderer.transform.right.ToString("F6")+" rendererU="+faceRenderer.transform.up.ToString("F6"));
        foreach(float yaw in new[]{-90f,-60f,60f,90f}) {
            var light=(Quaternion.AngleAxis(45,Vector3.up)*Vector3.forward+Vector3.up*.25f).normalized;
            var f=Quaternion.AngleAxis(yaw,Vector3.up)*head.forward;var r=Quaternion.AngleAxis(yaw,Vector3.up)*head.right;
            float angle=Mathf.Atan2(Vector3.Dot(light,r),Vector3.Dot(light,f))*Mathf.Rad2Deg;
            Debug.Log("BASIS PHASE10 yaw="+yaw+" lightWorld="+light.ToString("F6")+" relativeAzimuth="+angle.ToString("F4"));
        }
        } finally {
            if(AnimationMode.InAnimationMode()) AnimationMode.StopAnimationMode();
            if(component) typeof(ToonFaceHeadDirection).GetMethod("OnDisable",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(component,null);
            UnityEngine.Object.DestroyImmediate(player);
        }
        var quad=GameObject.CreatePrimitive(PrimitiveType.Quad);
        face=new Material(AssetDatabase.LoadAssetAtPath<Material>("Assets/_zProject/Materials/ConvertedToon/UCSSU_Head_Character.mat"));
        face.EnableKeyword("_TOON_DEBUG_BAND");face.SetFloat("_OutlineWidth",0);quad.GetComponent<Renderer>().sharedMaterial=face;
        camera=new GameObject("Basis capture camera").AddComponent<Camera>();camera.orthographic=true;camera.orthographicSize=.5f;camera.transform.position=new Vector3(0,0,-5);camera.clearFlags=CameraClearFlags.SolidColor;camera.backgroundColor=Color.black;camera.allowMSAA=false;camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
        sun=new GameObject("Basis key").AddComponent<Light>();sun.type=LightType.Directional;sun.shadows=LightShadows.None;sun.intensity=1;RenderSettings.sun=sun;RenderSettings.fog=false;Shader.SetGlobalFloat("_ToonNightGrade",0);
        foreach(float angle in new[]{0f,45f,90f,125f,-45f,-90f}) {
            string suffix=angle.ToString("+000;-000;000");Vector3 light=Quaternion.AngleAxis(angle,Vector3.up)*Vector3.forward;
            var baseline=Render("old_"+suffix,light,Vector3.forward,Vector3.right,false);
            var upright=Render("new_"+suffix,light,Vector3.forward,Vector3.right,true);
            Compare("upright angle="+angle,baseline,upright);
            var rawBind=Render("raw_bind_"+suffix,light,rawForward,rawRight,true);
            Compare("raw-bind angle="+angle,baseline,rawBind);
            var actualBind=Render("bind_"+suffix,light,bindForward,bindRight,true);
            Compare("actual-bind angle="+angle,baseline,actualBind);
            foreach(float yaw in new[]{-90f,-60f,60f,90f}) {
                var rot=Quaternion.AngleAxis(yaw,Vector3.up);
                var turned=Render("turn_"+yaw.ToString("+000;-000;000")+"_light_"+suffix,rot*light,rot*Vector3.forward,rot*Vector3.right,true);
                Compare("co-rotate angle="+angle+" yaw="+yaw,upright,turned);
            }
        }
        Debug.Log("BASIS SUMMARY comparisons=42 nonExact="+mismatchCases);
        foreach(var msg in ShaderUtil.GetShaderMessages(face.shader))Debug.Log("BASIS SHADER "+msg.severity+" "+msg.message);
        UnityEngine.Object.DestroyImmediate(face);
    }
}
