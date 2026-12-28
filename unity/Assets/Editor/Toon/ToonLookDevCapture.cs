using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public static class ToonLookDevCapture
{
    const string DirectoryPath = "Assets/_zProject/LookDev";
    const string ScenePath = DirectoryPath + "/ToonLookDev.unity";
    const string Output = "P:/Temp/celshade-ref/out/";

    static void CaptureDebug(Camera camera, UnityEngine.SceneManagement.Scene scene, Light sun)
    {
        var player=GameObject.Find("Unity-Chan"); foreach(var root in scene.GetRootGameObjects()) if(root!=player && root!=camera.gameObject && root.GetComponent<Light>()==null) root.SetActive(false);
        camera.clearFlags=CameraClearFlags.SolidColor; camera.backgroundColor=Color.black; camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
        var cyan=GameObject.Find("Cyan rim").GetComponent<Light>(); var pink=GameObject.Find("Magenta rim").GetComponent<Light>();
        var fill=GameObject.Find("Portrait fill"); if(fill) fill.SetActive(false);
        cyan.enabled=false; pink.enabled=false; Shader.SetGlobalFloat("_ToonDebugMode",1); Capture(camera,"debug_key_only.png");
        cyan.enabled=true; pink.enabled=true; sun.enabled=false; Shader.SetGlobalFloat("_ToonDebugMode",2); Capture(camera,"debug_rim_only.png");
        cyan.enabled=false; pink.enabled=false; Shader.SetGlobalFloat("_ToonDebugMode",3); camera.backgroundColor=Color.gray; Capture(camera,"debug_outline_only.png"); Shader.SetGlobalFloat("_ToonDebugMode",0);
    }

    public static void CaptureDiagnostics()
    {
        var scene=EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        CaptureDebug(Camera.main,scene,GameObject.Find("Portrait key").GetComponent<Light>());
    }

    public static void CaptureRimOcclusion()
    {
        var scene=EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        var camera=Camera.main;
        var player=GameObject.Find("Unity-Chan");
        foreach(var root in scene.GetRootGameObjects())
            if(root!=player && root!=camera.gameObject && root.GetComponent<Light>()==null) root.SetActive(false);
        camera.clearFlags=CameraClearFlags.SolidColor; camera.backgroundColor=Color.black;
        camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
        GameObject.Find("Cyan rim").GetComponent<Light>().enabled=false;
        GameObject.Find("Magenta rim").GetComponent<Light>().enabled=false;
        var fill=GameObject.Find("Portrait fill"); if(fill) fill.SetActive(false);
        var sun=GameObject.Find("Portrait key").GetComponent<Light>();
        sun.enabled=true; sun.shadows=LightShadows.Hard; sun.shadowStrength=1f; sun.shadowBias=0f; sun.shadowNormalBias=0f;
        sun.transform.rotation=Quaternion.LookRotation(-camera.transform.forward,Vector3.up); RenderSettings.sun=sun;
        var pipeline=GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        if(!pipeline || !pipeline.supportsMainLightShadows) throw new Exception("Main light shadows disabled in URP asset");
        camera.GetUniversalAdditionalCameraData().renderShadows=true;
        var bounds=new Bounds(); bool found=false;
        foreach(var renderer in player.GetComponentsInChildren<Renderer>(true)) if(renderer.enabled) { if(!found) { bounds=renderer.bounds; found=true; } else bounds.Encapsulate(renderer.bounds); }
        if(!found) throw new Exception("Player bounds not found");
        var blocker=GameObject.CreatePrimitive(PrimitiveType.Cube); blocker.name="Shadow-only occluder";
        blocker.transform.position=bounds.center-sun.transform.forward*2f; blocker.transform.rotation=sun.transform.rotation;
        blocker.transform.localScale=new Vector3(5,5,0.2f); blocker.GetComponent<Renderer>().shadowCastingMode=ShadowCastingMode.ShadowsOnly;
        Shader.SetGlobalFloat("_ToonDebugMode",2);
        blocker.SetActive(false); Capture(camera,"rim_unoccluded_v2.png");
        blocker.SetActive(true); Capture(camera,"rim_occluded_v2.png");
        Debug.Log("RIM OCCLUSION sun="+sun.transform.eulerAngles+" bounds="+bounds+" blocker="+blocker.transform.position+" shadows="+(pipeline && pipeline.supportsMainLightShadows)+" shadowDistance="+pipeline.shadowDistance);
        Shader.SetGlobalFloat("_ToonDebugMode",0);
    }

    public static void MeasureEightLights()
    {
        EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        var camera=Camera.main;
        var player=GameObject.Find("Unity-Chan");
        foreach(var existing in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
            if(existing.type!=LightType.Directional) existing.enabled=false;
        var pipeline=GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        if(pipeline) pipeline.maxAdditionalLightsCount=8;
        Debug.Log("EIGHT LIGHT SETTINGS perObject="+(pipeline?pipeline.maxAdditionalLightsCount:0)+" frameTimingStats="+PlayerSettings.enableFrameTimingStats);
        for(int i=0;i<8;i++)
        {
            var go=new GameObject("Timing light "+i);
            var light=go.AddComponent<Light>(); light.type=LightType.Point; light.range=8; light.intensity=1;
            float angle=i*Mathf.PI/4; go.transform.position=player.transform.position+new Vector3(Mathf.Sin(angle)*2,1.2f,Mathf.Cos(angle)*2);
        }
        var target=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR) { antiAliasing=4 };
        camera.targetTexture=target;
        int frame=0, count=0; double total=0;
        EditorApplication.CallbackFunction tick=null;
        tick=()=> {
            camera.Render(); FrameTimingManager.CaptureFrameTimings();
            var timings=new FrameTiming[1];
            if(frame++>30 && FrameTimingManager.GetLatestTimings(1,timings)>0 && timings[0].gpuFrameTime>0) { total+=timings[0].gpuFrameTime; count++; }
            if(frame<150) return;
            Debug.Log("EIGHT LIGHT GPU TIMING samples="+count+" mean_ms="+(count>0?(total/count).ToString("F3"):"unavailable"));
            EditorApplication.update-=tick; camera.targetTexture=null; target.Release(); UnityEngine.Object.DestroyImmediate(target); EditorApplication.Exit(0);
        };
        EditorApplication.update+=tick;
    }

    public static void CaptureAfter()
    {
        foreach(var name in new[]{"Custom/ToonLit","Custom/ToonEnvironment","Custom/ToonTerrain"})
        {
            var shader=Shader.Find(name); if(!shader) { Debug.LogError("SHADER MISSING "+name); continue; }
            foreach(var message in ShaderUtil.GetShaderMessages(shader)) Debug.Log("SHADER MESSAGE "+name+" "+message.severity+" "+message.message);
            Debug.Log("SHADER CHECK "+name+" supported="+shader.isSupported+" messages="+ShaderUtil.GetShaderMessages(shader).Length);
        }
        EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        Capture(Camera.main,"lookdev_after.png");
        CaptureWorld("Assets/_Client/Scenes/StarterTown/StarterTown.unity", "starter_after.png");
        CaptureWorld("Assets/_Client/Scenes/AdventureTrailWorld.unity", "adventure_after.png");
    }

    public static void CaptureWorldBefore()
    {
        CaptureWorld("Assets/_Client/Scenes/StarterTown/StarterTown.unity", "starter_before.png");
        CaptureWorld("Assets/_Client/Scenes/AdventureTrailWorld.unity", "adventure_before.png");
    }

    public static void CaptureWorldComparison()
    {
        CaptureWorldBefore();
        CaptureWorld("Assets/_Client/Scenes/StarterTown/StarterTown.unity", "starter_after.png");
        CaptureWorld("Assets/_Client/Scenes/AdventureTrailWorld.unity", "adventure_after.png");
    }

    public static void FixAndCaptureEyes()
    {
        const string materialPath="Assets/_zProject/Materials/ConvertedToon/UCSSU_EyesHL_Character.mat";
        var material=AssetDatabase.LoadAssetAtPath<Material>(materialPath);
        material.shader=Shader.Find("Custom/ToonEyeHighlight");
        material.SetColor("_BaseColor",new Color(1,1,1,0.12f));
        material.renderQueue=-1;
        EditorUtility.SetDirty(material); AssetDatabase.SaveAssets();
        var scene=EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        var source=GameObject.Find("Unity-Chan");
        foreach(var renderer in source.GetComponentsInChildren<Renderer>(true))
            foreach(var mat in renderer.sharedMaterials)
                if(mat==material) { renderer.enabled=true; Debug.Log("EYES HIGHLIGHT ENABLED "+renderer.name); }
        EditorSceneManager.MarkSceneDirty(scene); EditorSceneManager.SaveScene(scene);
        var srcAnimator=source.GetComponentInChildren<Animator>(true);
        var prefab=AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        var instance=(GameObject)PrefabUtility.InstantiatePrefab(prefab);
        var dstAnimator=instance.GetComponentInChildren<Animator>(true);
        dstAnimator.transform.SetPositionAndRotation(srcAnimator.transform.position,srcAnimator.transform.rotation);
        dstAnimator.transform.localScale=srcAnimator.transform.lossyScale;
        var pose=new HumanPose();
        using(var from=new HumanPoseHandler(srcAnimator.avatar,srcAnimator.transform))
        using(var to=new HumanPoseHandler(dstAnimator.avatar,dstAnimator.transform)) { from.GetHumanPose(ref pose); to.SetHumanPose(ref pose); }
        source.SetActive(false);
        var camera=Camera.main; camera.GetUniversalAdditionalCameraData().renderPostProcessing=false;
        var head=dstAnimator.GetBoneTransform(HumanBodyBones.Head);
        var center=head.position+Vector3.up*0.06f;
        camera.transform.position=center-camera.transform.forward*2.2f; camera.transform.LookAt(center);
        foreach(var renderer in instance.GetComponentsInChildren<Renderer>(true))
            foreach(var mat in renderer.sharedMaterials)
                if(mat==material) Debug.Log("PLAYER EYES HIGHLIGHT enabled="+renderer.enabled+" material="+mat.name);
        Capture(camera,"player_eyes.png");
    }

    public static void RefinePortrait()
    {
        var scene=EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        var camera=Camera.main;
        var animator=GameObject.Find("Unity-Chan").GetComponentInChildren<Animator>(true);
        var head=animator.GetBoneTransform(HumanBodyBones.Head).position;
        var hips=animator.GetBoneTransform(HumanBodyBones.Hips).position;
        var target=Vector3.Lerp(hips,head,0.72f);
        camera.transform.position=target-camera.transform.forward*3.2f;
        camera.transform.LookAt(target);
        GameObject.Find("Portrait key").GetComponent<Light>().intensity=1.2f;
        GameObject.Find("Cyan rim").GetComponent<Light>().intensity=2f;
        GameObject.Find("Magenta rim").GetComponent<Light>().intensity=1f;
        var fillObject=GameObject.Find("Portrait fill") ?? new GameObject("Portrait fill");
        var fillLight=fillObject.GetComponent<Light>(); if(!fillLight) fillLight=fillObject.AddComponent<Light>();
        fillLight.type=LightType.Point; fillLight.color=new Color(0.95f,0.97f,1f); fillLight.intensity=1.2f; fillLight.range=3;
        fillObject.transform.position=head-camera.transform.forward*1.2f+Vector3.up*0.2f;
        var profile=AssetDatabase.LoadAssetAtPath<VolumeProfile>(DirectoryPath+"/LookDevProfile.asset");
        if(profile.TryGet<DepthOfField>(out var dof))
        {
            dof.focusDistance.Override(Vector3.Dot(head-camera.transform.position,camera.transform.forward));
            EditorUtility.SetDirty(dof); EditorUtility.SetDirty(profile); AssetDatabase.SaveAssets();
        }
        EditorSceneManager.MarkSceneDirty(scene); EditorSceneManager.SaveScene(scene);
        Capture(camera,"lookdev_after.png");
    }

    public static void RefineCity()
    {
        var scene=EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        var old=GameObject.Find("Layered city detail"); if(old) UnityEngine.Object.DestroyImmediate(old);
        var group=new GameObject("Layered city detail");
        var building=AssetDatabase.LoadAssetAtPath<Material>(DirectoryPath+"/Building.mat");
        var cyan=AssetDatabase.LoadAssetAtPath<Material>(DirectoryPath+"/Cyan.mat");
        var pink=AssetDatabase.LoadAssetAtPath<Material>(DirectoryPath+"/Pink.mat");
        var window=AssetDatabase.LoadAssetAtPath<Material>(DirectoryPath+"/Window.mat");
        var rng=new System.Random(1407);
        for(int i=0;i<8;i++)
        {
            float side=i%2==0?-1:1, depth=6+(i/2)*3.2f;
            float x=side*(1.8f+(i/2)*0.65f), width=1.1f+(float)rng.NextDouble()*1.1f, height=3.5f+(float)rng.NextDouble()*3f;
            CityCube(group.transform,"City silhouette",new Vector3(x,height/2,depth),new Vector3(width,height,1),building);
            for(int row=0;row<7;row++) for(int col=0;col<3;col++)
            {
                if(rng.NextDouble()<0.35) continue;
                float xx=x+(col-1)*width*0.27f, yy=0.7f+row*height/8;
                var mat=rng.NextDouble()<0.17?(rng.NextDouble()<0.5?cyan:pink):window;
                CityCube(group.transform,"City window",new Vector3(xx,yy,depth-0.52f),new Vector3(width*0.13f,0.1f+(float)rng.NextDouble()*0.12f,0.03f),mat);
            }
            CityCube(group.transform,"Vertical neon",new Vector3(x+side*width*0.42f,height*0.6f,depth-0.56f),new Vector3(0.10f,height*0.52f,0.04f),i%4==0?cyan:pink);
        }
        EditorSceneManager.MarkSceneDirty(scene); EditorSceneManager.SaveScene(scene); Capture(Camera.main,"lookdev_after.png");
    }


    public static void AddLayeredNightDetails()
    {
        var scene=EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single); var camera=Camera.main;
        var existing=GameObject.Find("Phase4 depth lights"); if(existing) throw new Exception("Phase4 detail already exists");
        var root=new GameObject("Phase4 depth lights"); var rng=new System.Random(9012);
        var cyan=AssetDatabase.LoadAssetAtPath<Material>(DirectoryPath+"/Cyan.mat"); var pink=AssetDatabase.LoadAssetAtPath<Material>(DirectoryPath+"/Pink.mat"); var window=AssetDatabase.LoadAssetAtPath<Material>(DirectoryPath+"/Window.mat");
        for(int layer=0;layer<3;layer++) for(int i=0;i<30;i++)
        {
            float depth=10f+layer*12f; float side=i%2==0?-1f:1f;
            float x=0.5f+side*(0.26f+(float)rng.NextDouble()*0.23f); float y=0.08f+(float)rng.NextDouble()*0.82f;
            Vector3 pos=camera.ViewportToWorldPoint(new Vector3(x,y,depth)); float size=depth*0.002f*(1f+(float)rng.NextDouble()*2f);
            var mat=i%11==0?pink:(i%7==0?cyan:window);
            CityCube(root.transform,"Depth window",pos,new Vector3(size,size*(0.7f+(float)rng.NextDouble()),size*0.12f),mat);
        }
        for(int i=0;i<5;i++) {
            float side=i%2==0?-1f:1f, depth=8f+i*3.5f; var pos=camera.ViewportToWorldPoint(new Vector3(0.5f+side*(0.42f+i*0.009f),0.48f,depth));
            CityCube(root.transform,"Vertical neon depth",pos,new Vector3(depth*0.004f,depth*0.05f,0.05f),i%2==0?cyan:pink);
        }
        for(int i=0;i<8;i++) {
            float depth=5f+i*0.8f; var pos=camera.ViewportToWorldPoint(new Vector3(i%2==0?0.12f:0.88f,0.015f+(i%3)*0.016f,depth));
            CityCube(root.transform,"Wet road light glint",pos,new Vector3(depth*0.008f,depth*0.0009f,0.03f),i%2==0?cyan:pink);
        }
        EditorSceneManager.MarkSceneDirty(scene); EditorSceneManager.SaveScene(scene); Capture(camera,"lookdev_phase4_city.png");
    }

    static void CityCube(Transform parent,string name,Vector3 position,Vector3 scale,Material material)
    {
        var go=GameObject.CreatePrimitive(PrimitiveType.Cube); go.name=name; go.transform.SetParent(parent);
        go.transform.position=position; go.transform.localScale=scale; go.GetComponent<Renderer>().sharedMaterial=material;
        UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
    }

    public static void CaptureLookDevAfter()
    {
        EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        var shader=Shader.Find("Custom/ToonLit");
        foreach(var message in ShaderUtil.GetShaderMessages(shader)) Debug.Log("SHADER MESSAGE "+message.severity+" "+message.message);
        Capture(Camera.main,"lookdev_after.png");
        Debug.Log("SHADER CHECK Custom/ToonLit supported="+shader.isSupported+" messages="+ShaderUtil.GetShaderMessages(shader).Length);
    }

    public static void CaptureLookDevBefore()
    {
        EditorSceneManager.OpenScene(ScenePath,OpenSceneMode.Single);
        Capture(Camera.main,"lookdev_before.png");
    }

    static void CaptureWorld(string path, string filename)
    {
        var scene=EditorSceneManager.OpenScene(path,OpenSceneMode.Single);
        PlayerSpawnPoint spawn=null; foreach(var root in scene.GetRootGameObjects()) { spawn=root.GetComponentInChildren<PlayerSpawnPoint>(true); if(spawn) break; }
        if(!spawn) throw new Exception("No spawn in "+path);
        var go=new GameObject("Capture Camera"); var camera=go.AddComponent<Camera>(); camera.allowHDR=true; camera.farClipPlane=1000; camera.fieldOfView=55;
        camera.transform.position=spawn.transform.position+new Vector3(0,3,-8); camera.transform.LookAt(spawn.transform.position+new Vector3(0,1,12));
        go.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing=true;
        foreach(var v in UnityEngine.Object.FindObjectsByType<Volume>(FindObjectsSortMode.None))
            Debug.Log("EXISTING VOLUME "+path+" "+v.name+" priority="+v.priority+" global="+v.isGlobal+" weight="+v.weight+" profile="+(v.sharedProfile?v.sharedProfile.name:"null"));
        var volume=new GameObject("Toon World Volume (capture)").AddComponent<Volume>(); volume.isGlobal=true;
        volume.priority=filename.Contains("before") ? 100 : (path.Contains("StarterTown") ? -1 : 100);
        volume.sharedProfile=Resources.Load<VolumeProfile>("ToonWorldProfile");
        Debug.Log("CAPTURE TOON VOLUME "+filename+" priority="+volume.priority);
        Capture(camera,filename);
    }
    static void Capture(Camera camera,string filename)
    {
        if(!camera) throw new Exception("Camera missing"); Directory.CreateDirectory(Output);
        var rt=new RenderTexture(1280,720,24,RenderTextureFormat.DefaultHDR) { antiAliasing=4 }; camera.targetTexture=rt; camera.Render(); camera.Render(); camera.Render(); RenderTexture.active=rt;
        var image=new Texture2D(1280,720,TextureFormat.RGB24,false); image.ReadPixels(new Rect(0,0,1280,720),0,0); image.Apply(); File.WriteAllBytes(Output+filename,image.EncodeToPNG());
        RenderTexture.active=null; camera.targetTexture=null; rt.Release(); UnityEngine.Object.DestroyImmediate(rt); UnityEngine.Object.DestroyImmediate(image); Debug.Log("CAPTURED "+Output+filename);
    }
}
