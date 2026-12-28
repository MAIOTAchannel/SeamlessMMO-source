using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public static class ToonFaceCoRotateCapture
{
    public static void Capture()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        RenderSettings.ambientMode=AmbientMode.Flat;RenderSettings.ambientLight=new Color(.3f,.3f,.3f);RenderSettings.fog=false;
        var root=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        foreach(var b in root.GetComponentsInChildren<MonoBehaviour>(true))b.enabled=false;
        var animator=root.GetComponentInChildren<Animator>(true);
        var clip=AssetDatabase.LoadAllAssetsAtPath("Assets/_Shared/ThirdParty/StandardAssetsCharacters/Animations/Idle.fbx").OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
        AnimationMode.StartAnimationMode();AnimationMode.BeginSampling();AnimationMode.SampleAnimationClip(animator.gameObject,clip,.7f);AnimationMode.EndSampling();
        var head=animator.GetBoneTransform(HumanBodyBones.Head);var component=root.GetComponent<ToonFaceHeadDirection>();
        if(!head || !component)throw new Exception("head or direction component missing");
        var flags=BindingFlags.Instance|BindingFlags.NonPublic;var on=typeof(ToonFaceHeadDirection).GetMethod("OnEnable",flags);var off=typeof(ToonFaceHeadDirection).GetMethod("OnDisable",flags);var update=typeof(ToonFaceHeadDirection).GetMethod("UpdateDirection",flags);
        var forward=Vector3.ProjectOnPlane(root.transform.forward,Vector3.up).normalized;var center=head.position+Vector3.up*.08f;
        var camera=new GameObject("Head turn camera").AddComponent<Camera>();camera.fieldOfView=27;camera.clearFlags=CameraClearFlags.SolidColor;camera.backgroundColor=new Color(.18f,.18f,.18f);camera.transform.position=center+forward*1.15f;camera.transform.LookAt(center);camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
        var sun=new GameObject("Head turn key").AddComponent<Light>();sun.type=LightType.Directional;sun.intensity=1;sun.shadows=LightShadows.None;var light=(Quaternion.AngleAxis(45,Vector3.up)*forward+Vector3.up*.25f).normalized;sun.transform.rotation=Quaternion.LookRotation(-light,Vector3.up);RenderSettings.sun=sun;Shader.SetGlobalFloat("_ToonNightGrade",0);
        var initial=head.rotation;var names=new[]{"upright","yaw_m90","yaw_m60","yaw_p60","yaw_p90"};
        var rotations=new[]{Quaternion.identity,Quaternion.AngleAxis(-90,Vector3.up),Quaternion.AngleAxis(-60,Vector3.up),Quaternion.AngleAxis(60,Vector3.up),Quaternion.AngleAxis(90,Vector3.up)};
        var output="P:/Temp/celshade-ref/out/phase11/subject";Directory.CreateDirectory(output);
        for(int i=0;i<names.Length;i++) foreach(bool after in new[]{false,true}) {
            off.Invoke(component,null);head.rotation=rotations[i]*initial;
            sun.transform.rotation=Quaternion.LookRotation(-(rotations[i]*light),Vector3.up);
            if(after) {on.Invoke(component,null);update.Invoke(component,null);}
            // Camera.Render in batch mode can reuse the previous skinned GPU pose.
            // Bake the current bone pose to temporary meshes for an exact still image.
            var sourceRenderers=root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r=>r.enabled).ToArray();
            Renderer faceProxy=null;var proxies=new System.Collections.Generic.List<GameObject>();var bakedMeshes=new System.Collections.Generic.List<Mesh>();
            foreach(var source in sourceRenderers) {
                var mesh=new Mesh();source.BakeMesh(mesh);bakedMeshes.Add(mesh);
                var proxy=new GameObject("pose snapshot");proxy.transform.SetParent(source.transform,false);
                proxy.AddComponent<MeshFilter>().sharedMesh=mesh;var renderer=proxy.AddComponent<MeshRenderer>();renderer.sharedMaterials=source.sharedMaterials;renderer.shadowCastingMode=source.shadowCastingMode;renderer.receiveShadows=source.receiveShadows;
                if(source.name=="Head_Def") faceProxy=renderer;proxies.Add(proxy);source.enabled=false;
            }
            if(!faceProxy) throw new Exception("Face snapshot missing");
            var faceCenter=faceProxy.bounds.center+head.up*.035f;
            camera.transform.position=faceCenter+head.forward*1.2f;camera.transform.LookAt(faceCenter,head.up);
            var rt=new RenderTexture(720,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};camera.targetTexture=rt;camera.Render();camera.Render();RenderTexture.active=rt;
            var tex=new Texture2D(720,720,TextureFormat.RGB24,false);tex.ReadPixels(new Rect(0,0,720,720),0,0);tex.Apply();File.WriteAllBytes(Path.Combine(output,(after?"after_":"before_")+names[i]+".png"),tex.EncodeToPNG());
            camera.targetTexture=null;RenderTexture.active=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(tex);
            var debug=new Material(faceProxy.sharedMaterial);debug.EnableKeyword("_TOON_DEBUG_BAND");faceProxy.sharedMaterial=debug;
            var black=new Material(Shader.Find("Universal Render Pipeline/Unlit"));black.SetColor("_BaseColor",Color.black);
            foreach(var proxy in proxies) {var rr=proxy.GetComponent<MeshRenderer>();if(rr!=faceProxy)rr.sharedMaterials=rr.sharedMaterials.Select(m=>black).ToArray();}
            var bands=new RenderTexture(720,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};camera.targetTexture=bands;camera.Render();camera.Render();RenderTexture.active=bands;
            var bandImage=new Texture2D(720,720,TextureFormat.RGB24,false);bandImage.ReadPixels(new Rect(0,0,720,720),0,0);bandImage.Apply();File.WriteAllBytes(Path.Combine(output,(after?"after_band_":"before_band_")+names[i]+".png"),bandImage.EncodeToPNG());
            camera.targetTexture=null;RenderTexture.active=null;bands.Release();UnityEngine.Object.DestroyImmediate(bands);UnityEngine.Object.DestroyImmediate(bandImage);UnityEngine.Object.DestroyImmediate(debug);UnityEngine.Object.DestroyImmediate(black);
            foreach(var source in sourceRenderers) source.enabled=true;foreach(var proxy in proxies) UnityEngine.Object.DestroyImmediate(proxy);foreach(var mesh in bakedMeshes) UnityEngine.Object.DestroyImmediate(mesh);
            Debug.Log("HEAD TURN "+names[i]+" after="+after+" headForward="+head.forward+" rootForward="+root.transform.forward);
        }
        off.Invoke(component,null);AnimationMode.StopAnimationMode();foreach(var m in ShaderUtil.GetShaderMessages(Shader.Find("Custom/ToonLit")))Debug.Log("HEAD TURN SHADER "+m.severity+" "+m.message);
    }
}
