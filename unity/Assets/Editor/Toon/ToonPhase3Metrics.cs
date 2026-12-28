using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// Editor-only diagnostic. Each isolated pass uses the same camera and dimensions.
public static class ToonPhase3Metrics
{
    const int Width=1920, Height=1080;
    const string Scene="Assets/_zProject/LookDev/ToonLookDev.unity";
    [Serializable] sealed class Metrics
    {
        public int iteration, characterPixels, classifiedPixels, facePixels, isolatedDarkComponents;
        public float brightFraction, middleFraction, shadowBandFraction, nonBrightFraction, nonBrightHueDegrees, nonBrightSaturation, brightToNonBrightMedianRatio;
        public float faceNonBrightFraction, faceMeanLuminance, bodyBrightMedianLuminance, faceToBodyBrightRatio, rimNonBrightEdgeCoverage, rimPeakHdr, faceRimFraction;
        public float characterBackgroundMedianRatio, backgroundMeanSrgb, outlineWidthEstimatePx;
        public string notes="Face metrics use visible Head material pixels inside the head-bone rectangle; hair and eyes are occluders. Body bright median excludes this face mask. Bands use main-light ramp and shadow; non-bright is middle plus shadow band, including hue, brightness ratio and rim edge metrics. Rim threshold=0.1 linear. Outline width is an area/perimeter estimate including interior strokes.";
    }
    static Texture2D Render(Camera camera, bool hdr)
    {
        var rt=new RenderTexture(Width,Height,24,RenderTextureFormat.DefaultHDR,RenderTextureReadWrite.Default) { antiAliasing=1 };
        camera.targetTexture=rt; camera.Render(); camera.Render(); RenderTexture.active=rt;
        var tex=new Texture2D(Width,Height,hdr?TextureFormat.RGBAHalf:TextureFormat.RGBA32,false, hdr);
        tex.ReadPixels(new Rect(0,0,Width,Height),0,0); tex.Apply();
        RenderTexture.active=null; camera.targetTexture=null; rt.Release(); UnityEngine.Object.DestroyImmediate(rt); return tex;
    }
    static float Lum(Color c) => 0.2126f*c.r+0.7152f*c.g+0.0722f*c.b;
    static float Median(List<float> a) { if(a.Count==0) return 0; a.Sort(); return a[a.Count/2]; }
    static bool Edge(bool[] mask,int x,int y,int d) {
        for(int yy=-d;yy<=d;yy++) for(int xx=-d;xx<=d;xx++) { int nx=x+xx,ny=y+yy; if(nx<0||ny<0||nx>=Width||ny>=Height||!mask[ny*Width+nx]) return true; } return false;
    }
    public static void Run()
    {
        int iter=int.TryParse(Environment.GetEnvironmentVariable("TOON_ITER"),out int n)?n:0;
        string path="P:/Temp/celshade-ref/out/phase3/iter"+iter+"/"; Directory.CreateDirectory(path);
        EditorSceneManager.OpenScene(Scene,OpenSceneMode.Single);
        var camera=Camera.main; var player=GameObject.Find("Unity-Chan");
        if(iter>0 && iter<=5) Configure(iter,player);
        if(iter>=6) ConfigureFace(iter,player);
        foreach(var light in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None)) Debug.Log("PHASE3 LIGHT "+light.name+" type="+light.type+" intensity="+light.intensity+" pos="+light.transform.position.ToString("F3")+" rot="+light.transform.eulerAngles.ToString("F2"));
        var animator=player.GetComponentInChildren<Animator>(true); var head=animator.GetBoneTransform(HumanBodyBones.Head);
        var sizing=new RenderTexture(Width,Height,0); camera.targetTexture=sizing;
        var faceCenter=head.position+Vector3.up*0.045f+camera.transform.right*0.04f;
        var center=camera.WorldToScreenPoint(faceCenter);
        var right=camera.WorldToScreenPoint(faceCenter+camera.transform.right*0.055f);
        var up=camera.WorldToScreenPoint(faceCenter+camera.transform.up*0.065f);
        camera.targetTexture=null; sizing.Release(); UnityEngine.Object.DestroyImmediate(sizing);
        int x0=Mathf.Clamp(Mathf.RoundToInt(center.x-Mathf.Abs(right.x-center.x)),0,Width-1), x1=Mathf.Clamp(Mathf.RoundToInt(center.x+Mathf.Abs(right.x-center.x)),0,Width-1);
        int y0=Mathf.Clamp(Mathf.RoundToInt(center.y-Mathf.Abs(up.y-center.y)),0,Height-1), y1=Mathf.Clamp(Mathf.RoundToInt(center.y+Mathf.Abs(up.y-center.y)),0,Height-1);
        Debug.Log("PHASE3 FACE RECT "+x0+","+y0+"-"+x1+","+y1);
        var final=Render(camera,false); File.WriteAllBytes(path+"lookdev.png",final.EncodeToPNG()); var finalPixels=final.GetPixels();
        var all=player.GetComponentsInChildren<Transform>(true); var layers=new int[all.Length];
        for(int i=0;i<all.Length;i++) { layers[i]=all[i].gameObject.layer; all[i].gameObject.layer=30; }
        var renderers=player.GetComponentsInChildren<Renderer>(true); var originals=new Material[renderers.Length][];
        var clones=new List<Material>(); var white=new Material(Shader.Find("Universal Render Pipeline/Unlit")); white.SetColor("_BaseColor",Color.white);
        int oldMask=camera.cullingMask; var oldClear=camera.clearFlags; var oldColor=camera.backgroundColor;
        var data=camera.GetUniversalAdditionalCameraData(); bool oldPost=data.renderPostProcessing;
        camera.cullingMask=1<<30; camera.clearFlags=CameraClearFlags.SolidColor; camera.backgroundColor=Color.black; data.renderPostProcessing=false;
        for(int i=0;i<renderers.Length;i++) { originals[i]=renderers[i].sharedMaterials; var mats=new Material[originals[i].Length]; for(int j=0;j<mats.Length;j++) mats[j]=white; renderers[i].sharedMaterials=mats; }
        var maskTex=Render(camera,false); File.WriteAllBytes(path+"mask.png",maskTex.EncodeToPNG()); var maskColors=maskTex.GetPixels();
        var black=new Material(Shader.Find("Universal Render Pipeline/Unlit")); black.SetColor("_BaseColor",Color.black);
        for(int i=0;i<renderers.Length;i++) { var mats=new Material[originals[i].Length]; for(int j=0;j<mats.Length;j++) mats[j]=originals[i][j] && originals[i][j].name.IndexOf("Head_Character",StringComparison.OrdinalIgnoreCase)>=0 ? white : black; renderers[i].sharedMaterials=mats; }
        var faceTex=Render(camera,false); File.WriteAllBytes(path+"face_mask.png",faceTex.EncodeToPNG()); var faceColors=faceTex.GetPixels();
        for(int i=0;i<renderers.Length;i++) {
            var mats=new Material[originals[i].Length]; for(int j=0;j<mats.Length;j++) { var source=originals[i][j]; if(!source) continue; var mat=new Material(source); clones.Add(mat); if(mat.shader.name=="Custom/ToonLit") { mat.EnableKeyword("_TOON_DEBUG_BAND"); mat.SetFloat("_OutlineWidth",0); } mats[j]=mat; } renderers[i].sharedMaterials=mats;
        }
        var bandTex=Render(camera,false); File.WriteAllBytes(path+"band.png",bandTex.EncodeToPNG()); var bands=bandTex.GetPixels();
        foreach(var mat in clones) if(mat.shader.name=="Custom/ToonLit") mat.DisableKeyword("_TOON_DEBUG_BAND");
        var lit=Render(camera,false); File.WriteAllBytes(path+"character_lit.png",lit.EncodeToPNG()); var litPixels=lit.GetPixels();
        var eyeStates=new Dictionary<Renderer,bool>();
        foreach(var renderer in renderers) if(renderer.name.IndexOf("EyesHL",StringComparison.OrdinalIgnoreCase)>=0) { eyeStates[renderer]=renderer.enabled; renderer.enabled=false; }
        Shader.SetGlobalFloat("_ToonDebugMode",2); var rim=Render(camera,true); Shader.SetGlobalFloat("_ToonDebugMode",0);
        foreach(var pair in eyeStates) pair.Key.enabled=pair.Value;
        File.WriteAllBytes(path+"rim.exr",rim.EncodeToEXR(Texture2D.EXRFlags.OutputAsFloat)); var rimPixels=rim.GetPixels();
        var rimPng=RenderRimPreview(rimPixels); File.WriteAllBytes(path+"rim.png",rimPng.EncodeToPNG());
        for(int i=0;i<renderers.Length;i++) { var mats=renderers[i].sharedMaterials; for(int j=0;j<mats.Length;j++) if(mats[j] && originals[i][j] && mats[j].shader.name=="Custom/ToonLit") mats[j].SetFloat("_OutlineWidth",originals[i][j].GetFloat("_OutlineWidth")); }
        foreach(var pair in eyeStates) pair.Key.enabled=false;
        Shader.SetGlobalFloat("_ToonDebugMode",3); var outline=Render(camera,false); Shader.SetGlobalFloat("_ToonDebugMode",0);
        foreach(var pair in eyeStates) pair.Key.enabled=pair.Value;
        File.WriteAllBytes(path+"outline.png",outline.EncodeToPNG()); var outlinePixels=outline.GetPixels();
        for(int i=0;i<renderers.Length;i++) renderers[i].sharedMaterials=originals[i];
        for(int i=0;i<all.Length;i++) all[i].gameObject.layer=layers[i];
        camera.cullingMask=oldMask; camera.clearFlags=oldClear; camera.backgroundColor=oldColor; data.renderPostProcessing=oldPost;
        var m=new Metrics { iteration=iter }; int size=Width*Height; var mask=new bool[size]; var shaded=new bool[size]; var dark=new bool[size];
        var brightL=new List<float>(); var bodyBrightL=new List<float>(); var shadowL=new List<float>(); var charL=new List<float>(); var bgL=new List<float>();
        int shadowCount=0, middleCount=0, shadowBandCount=0, faceShadow=0,faceRim=0,edge=0,rimEdge=0,outlineCount=0; double bgSum=0,faceLum=0,hr=0,hg=0,hb=0; int hueCount=0;
        for(int i=0;i<size;i++) mask[i]=maskColors[i].maxColorComponent>0.5f;
        for(int i=0;i<size;i++) { dark[i]=Lum(outlinePixels[i])>0.01f; if(dark[i]) outlineCount++; }
        for(int y=0;y<Height;y++) for(int x=0;x<Width;x++) {
            int i=y*Width+x; var c=finalPixels[i]; float lum=Lum(c); if(!mask[i]) { bgL.Add(lum); bgSum+=(c.r+c.g+c.b)/3; continue; }
            m.characterPixels++; charL.Add(lum); var b=bands[i]; bool valid=Mathf.Max(b.r,b.g,b.b)>0.75f && (b.r+b.g+b.b)<1.3f;
            bool isFace=x>=x0&&x<=x1&&y>=y0&&y<=y1&&faceColors[i].maxColorComponent>0.5f;
            bool isShadow=valid && b.r<0.5f; shaded[i]=isShadow; if(valid) { m.classifiedPixels++; if(isShadow) { shadowCount++; if(b.g>b.b) middleCount++; else shadowBandCount++; shadowL.Add(lum); hr+=c.r; hg+=c.g; hb+=c.b; hueCount++; } else { brightL.Add(lum); if(!isFace) bodyBrightL.Add(lum); } }
            float r=Lum(rimPixels[i]); m.rimPeakHdr=Mathf.Max(m.rimPeakHdr,r); bool atEdge=Edge(mask,x,y,3);
            if(atEdge && isShadow) { edge++; if(r>0.1f) rimEdge++; }
            if(isFace) { m.facePixels++; faceLum+=lum; if(isShadow) faceShadow++; if(r>0.1f) faceRim++; }
        }
        m.nonBrightFraction=m.classifiedPixels>0?(float)shadowCount/m.classifiedPixels:0;
        m.middleFraction=m.classifiedPixels>0?(float)middleCount/m.classifiedPixels:0;
        m.shadowBandFraction=m.classifiedPixels>0?(float)shadowBandCount/m.classifiedPixels:0;
        m.brightFraction=m.classifiedPixels>0?(float)(m.classifiedPixels-shadowCount)/m.classifiedPixels:0;
        if(hueCount>0) { Color.RGBToHSV(new Color((float)(hr/hueCount),(float)(hg/hueCount),(float)(hb/hueCount)),out float h,out float s,out _); m.nonBrightHueDegrees=h*360; m.nonBrightSaturation=s; }
        m.brightToNonBrightMedianRatio=Median(brightL)/Mathf.Max(0.0001f,Median(shadowL)); m.faceNonBrightFraction=m.facePixels>0?(float)faceShadow/m.facePixels:0;
        m.faceMeanLuminance=m.facePixels>0?(float)(faceLum/m.facePixels):0; m.bodyBrightMedianLuminance=Median(bodyBrightL); m.faceToBodyBrightRatio=m.faceMeanLuminance/Mathf.Max(0.0001f,m.bodyBrightMedianLuminance);
        m.rimNonBrightEdgeCoverage=edge>0?(float)rimEdge/edge:0; m.faceRimFraction=m.facePixels>0?(float)faceRim/m.facePixels:0;
        m.characterBackgroundMedianRatio=Median(charL)/Mathf.Max(0.0001f,Median(bgL)); m.backgroundMeanSrgb=(float)(bgSum/Math.Max(1,bgL.Count))*255;
        int perimeter=0; for(int y=1;y<Height-1;y++) for(int x=1;x<Width-1;x++) { int i=y*Width+x; if(mask[i]&&Edge(mask,x,y,1)) perimeter++; }
        m.outlineWidthEstimatePx=perimeter>0?(float)outlineCount/perimeter:0;
        var queue=new Queue<int>(); for(int i=0;i<size;i++) if(dark[i]) { int count=0; dark[i]=false; queue.Enqueue(i); while(queue.Count>0) { int p=queue.Dequeue(); count++; int x=p%Width,y=p/Width; for(int yy=-1;yy<=1;yy++) for(int xx=-1;xx<=1;xx++) { int nx=x+xx,ny=y+yy; if(nx<0||ny<0||nx>=Width||ny>=Height) continue; int q=ny*Width+nx; if(dark[q]) { dark[q]=false; queue.Enqueue(q); } } } if(count<=4) m.isolatedDarkComponents++; }
        File.WriteAllText(path+"metrics.json",JsonUtility.ToJson(m,true));
        Debug.Log("PHASE3 METRICS "+JsonUtility.ToJson(m));
        foreach(var mat in clones) UnityEngine.Object.DestroyImmediate(mat); UnityEngine.Object.DestroyImmediate(white); UnityEngine.Object.DestroyImmediate(black);
        foreach(var tex in new[]{final,maskTex,faceTex,bandTex,lit,rim,rimPng,outline}) UnityEngine.Object.DestroyImmediate(tex);
    }
    public static void InspectFace()
    {
        EditorSceneManager.OpenScene(Scene,OpenSceneMode.Single);
        var player=GameObject.Find("Unity-Chan"); var animator=player.GetComponentInChildren<Animator>(true);
        var head=animator.GetBoneTransform(HumanBodyBones.Head);
        foreach(var r in player.GetComponentsInChildren<SkinnedMeshRenderer>(true)) foreach(var mat in r.sharedMaterials)
            if(mat && mat.name.IndexOf("Head_Character",StringComparison.OrdinalIgnoreCase)>=0)
                Debug.Log("FACE GEOMETRY "+r.name+" localBounds="+r.localBounds+" worldBounds="+r.bounds+" head="+head.position.ToString("F4")+" localHead="+r.transform.InverseTransformPoint(head.position).ToString("F4")+" pos="+r.transform.position.ToString("F4"));
    }
    public static void CapturePrefabFace()
    {
        EditorSceneManager.OpenScene(Scene,OpenSceneMode.Single);
        var source=GameObject.Find("Unity-Chan"); var src=source.GetComponentInChildren<Animator>(true);
        var asset=AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        var instance=(GameObject)PrefabUtility.InstantiatePrefab(asset); var dst=instance.GetComponentInChildren<Animator>(true);
        dst.transform.SetPositionAndRotation(src.transform.position,src.transform.rotation); dst.transform.localScale=src.transform.lossyScale;
        var pose=new HumanPose();
        using(var from=new HumanPoseHandler(src.avatar,src.transform)) using(var to=new HumanPoseHandler(dst.avatar,dst.transform)) { from.GetHumanPose(ref pose); to.SetHumanPose(ref pose); }
        Debug.Log("PREFAB FACE MESH "+instance.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length);
        source.SetActive(false);
        var camera=Camera.main; var head=dst.GetBoneTransform(HumanBodyBones.Head); var center=head.position+Vector3.up*0.04f;
        camera.transform.position=center-camera.transform.forward*3.2f; camera.transform.LookAt(center);
        var image=Render(camera,false); File.WriteAllBytes("P:/Temp/celshade-ref/out/phase3/iter6/player_prefab.png",image.EncodeToPNG()); UnityEngine.Object.DestroyImmediate(image);
        foreach(var name in new[]{"Custom/ToonLit","Custom/ToonEnvironment","Custom/ToonTerrain"}) { var shader=Shader.Find(name); foreach(var msg in ShaderUtil.GetShaderMessages(shader)) Debug.Log("FACE SHADER MESSAGE "+name+" "+msg.severity+" "+msg.message); Debug.Log("FACE SHADER CHECK "+name+" supported="+shader.isSupported+" messages="+ShaderUtil.GetShaderMessages(shader).Length); }
    }
    static void Configure(int iteration, GameObject player)
    {
        float[] yaw={130,55,65,75,75,75}; float[] fill={1.2f,0.20f,0.16f,0.12f,0.08f,0.05f};
        int k=Mathf.Clamp(iteration,1,5);
        var sun=GameObject.Find("Portrait key").GetComponent<Light>(); sun.transform.rotation=Quaternion.Euler(28,yaw[k],0); sun.intensity=1.2f;
        GameObject.Find("Portrait fill").GetComponent<Light>().intensity=fill[k];
        GameObject.Find("Cyan rim").GetComponent<Light>().intensity=6f;
        GameObject.Find("Magenta rim").GetComponent<Light>().intensity=iteration>=5?3.5f:4f;
        RenderSettings.ambientIntensity=0.25f;
        var unique=new HashSet<Material>();
        foreach(var renderer in player.GetComponentsInChildren<Renderer>(true)) foreach(var mat in renderer.sharedMaterials)
            if(mat && mat.shader && mat.shader.name=="Custom/ToonLit" && unique.Add(mat))
            {
                mat.SetColor("_ShadeColor",new Color(0.035f,0.10f,0.48f));
                mat.SetFloat("_ShadowStrength",1f);
                bool thin=mat.name.IndexOf("Hair",StringComparison.OrdinalIgnoreCase)>=0 || mat.name.IndexOf("Eyes",StringComparison.OrdinalIgnoreCase)>=0 || mat.name.IndexOf("Zipper",StringComparison.OrdinalIgnoreCase)>=0 || mat.name.IndexOf("Head_",StringComparison.OrdinalIgnoreCase)>=0 || mat.name.IndexOf("Skin",StringComparison.OrdinalIgnoreCase)>=0;
                mat.SetFloat("_OutlineWidth",thin?0f:1.5f);
                if(mat.name.IndexOf("Head_Character",StringComparison.OrdinalIgnoreCase)>=0) mat.SetFloat("_FaceNormalBlend",1f);
                EditorUtility.SetDirty(mat);
            }
        AssetDatabase.SaveAssets(); EditorSceneManager.MarkSceneDirty(player.scene); EditorSceneManager.SaveScene(player.scene);
    }
    static void ConfigureFace(int iteration, GameObject player)
    {
        float[] bias={0.82f,0.9f,0.97f}; float[] brightness={1f,0.85f,0.72f};
        int k=iteration>=9 ? 0 : Mathf.Clamp(iteration-6,0,2);
        var face=AssetDatabase.LoadAssetAtPath<Material>("Assets/_zProject/Materials/ConvertedToon/UCSSU_Head_Character.mat");
        face.SetFloat("_FaceNormalBlend",1f); face.SetFloat("_FaceSphericalNormal",1f);
        face.SetFloat("_FaceLightBias",bias[k]); face.SetFloat("_FaceBrightness",brightness[k]);
        EditorUtility.SetDirty(face); AssetDatabase.SaveAssets();
        // Face mesh is assigned by the reversible ToonFaceNormalBake tool.
    }
    static Texture2D RenderRimPreview(Color[] pixels) { var t=new Texture2D(Width,Height,TextureFormat.RGBA32,false); t.SetPixels(pixels); t.Apply(); return t; }
}
