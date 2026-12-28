#if !UNITY_SERVER
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// Inert in normal players. Activated only by the explicit command-line flag.
internal sealed class ToonGpuBenchmark : MonoBehaviour
{
    private readonly List<double> gpuMs=new List<double>();
    private int frames;
    private string output;
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Install()
    {
        if(Array.IndexOf(Environment.GetCommandLineArgs(),"-toon-gpu-bench")<0) return;
        new GameObject("Toon GPU benchmark").AddComponent<ToonGpuBenchmark>();
    }
    private void Start()
    {
        foreach(string arg in Environment.GetCommandLineArgs()) if(arg.StartsWith("-toon-gpu-output=")) output=arg.Substring("-toon-gpu-output=".Length);
        if(string.IsNullOrEmpty(output)) output=Path.Combine(Application.persistentDataPath,"toon-gpu.txt");
        Application.runInBackground=true; QualitySettings.vSyncCount=0; Application.targetFrameRate=-1;
        var pipeline=GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        if(pipeline) pipeline.maxAdditionalLightsCount=8;
        foreach(var light in FindObjectsByType<Light>(FindObjectsSortMode.None)) if(light.type!=LightType.Directional) light.enabled=false;
        var player=GameObject.Find("Unity-Chan");
        if(!player) { File.WriteAllText(output,"ERROR: Unity-Chan missing"); Application.Quit(1); return; }
        for(int i=0;i<8;i++) {
            var go=new GameObject("Benchmark point light "+i); var light=go.AddComponent<Light>();
            light.type=LightType.Point; light.range=8; light.intensity=1;
            float angle=i*Mathf.PI/4; go.transform.position=player.transform.position+new Vector3(Mathf.Sin(angle)*2,1.2f,Mathf.Cos(angle)*2);
        }
        Debug.Log("TOON GPU BENCHMARK: point lights=8, per-object limit="+(pipeline?pipeline.maxAdditionalLightsCount:0));
    }
    private void OnEnable() { RenderPipelineManager.endCameraRendering+=OnCameraRendered; }
    private void OnDisable() { RenderPipelineManager.endCameraRendering-=OnCameraRendered; }
    private void OnCameraRendered(ScriptableRenderContext context, Camera camera)
    {
        if(camera!=Camera.main) return;
        FrameTimingManager.CaptureFrameTimings(); var timings=new FrameTiming[1];
        if(frames>=60 && FrameTimingManager.GetLatestTimings(1,timings)>0 && timings[0].gpuFrameTime>0) gpuMs.Add(timings[0].gpuFrameTime);
        if(++frames<360) return;
        gpuMs.Sort(); double sum=0; foreach(var value in gpuMs) sum+=value;
        string text="frames="+frames+" measured_frames=300 valid_samples="+gpuMs.Count+" mean_ms="+(gpuMs.Count>0?(sum/gpuMs.Count).ToString("F4",System.Globalization.CultureInfo.InvariantCulture):"unavailable")+" p95_ms="+(gpuMs.Count>0?gpuMs[Mathf.CeilToInt(gpuMs.Count*0.95f)-1].ToString("F4",System.Globalization.CultureInfo.InvariantCulture):"unavailable");
        Directory.CreateDirectory(Path.GetDirectoryName(output)); File.WriteAllText(output,text); Debug.Log("TOON GPU RESULT "+text); Application.Quit();
    }
}
#endif
