using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public static class ToonFaceAnimationStudy
{
    public static void Capture()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        RenderSettings.ambientMode=AmbientMode.Flat; RenderSettings.ambientLight=new Color(.3f,.3f,.3f); RenderSettings.fog=false;
        var root=(GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        foreach(var behaviour in root.GetComponentsInChildren<MonoBehaviour>(true)) behaviour.enabled=false;
        var animator=root.GetComponentInChildren<Animator>(true); var head=animator.GetBoneTransform(HumanBodyBones.Head);
        var camera=new GameObject("Face animation camera").AddComponent<Camera>(); camera.fieldOfView=27; camera.clearFlags=CameraClearFlags.SolidColor; camera.backgroundColor=new Color(.18f,.18f,.18f); camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
        var sun=new GameObject("Face animation key").AddComponent<Light>(); sun.type=LightType.Directional; sun.intensity=1;sun.shadows=LightShadows.None; RenderSettings.sun=sun; Shader.SetGlobalFloat("_ToonNightGrade",0);
        var forward=Vector3.ProjectOnPlane(root.transform.forward,Vector3.up).normalized; var direction=(Quaternion.AngleAxis(45,Vector3.up)*forward+Vector3.up*.25f).normalized;
        sun.transform.rotation=Quaternion.LookRotation(-direction,Vector3.up);
        var output="P:/Temp/celshade-ref/out/phase9/animation"; Directory.CreateDirectory(output);
        foreach(var name in new[]{"Idle","Walk"}) {
            var path="Assets/_Shared/ThirdParty/StandardAssetsCharacters/Animations/"+name+".fbx";
            var clip=AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().First(c=>!c.name.StartsWith("__preview"));
            AnimationMode.StartAnimationMode();
            for(int frame=0;frame<3;frame++) {
                float time=clip.length*frame/3f; AnimationMode.BeginSampling();AnimationMode.SampleAnimationClip(animator.gameObject,clip,time);AnimationMode.EndSampling();
                var center=head.position+Vector3.up*.08f; camera.transform.position=center+forward*1.15f; camera.transform.LookAt(center);
                var rt=new RenderTexture(720,720,24,RenderTextureFormat.DefaultHDR){antiAliasing=4};camera.targetTexture=rt;camera.Render();camera.Render();RenderTexture.active=rt;
                var image=new Texture2D(720,720,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,720,720),0,0);image.Apply();File.WriteAllBytes(Path.Combine(output,name+"_"+frame+".png"),image.EncodeToPNG());
                camera.targetTexture=null;RenderTexture.active=null;rt.Release();UnityEngine.Object.DestroyImmediate(rt);UnityEngine.Object.DestroyImmediate(image);
                Debug.Log("FACE ANIMATION "+name+" time="+time+" headRotation="+head.rotation.eulerAngles);
            }
            AnimationMode.StopAnimationMode();
        }
        foreach(var message in ShaderUtil.GetShaderMessages(Shader.Find("Custom/ToonLit"))) Debug.Log("FACE ANIMATION SHADER "+message.severity+" "+message.message);
    }
}
