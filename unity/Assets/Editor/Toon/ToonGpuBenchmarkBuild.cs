using System;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

public static class ToonGpuBenchmarkBuild
{
    public static void Build()
    {
        bool previous=PlayerSettings.enableFrameTimingStats;
        try
        {
            PlayerSettings.enableFrameTimingStats=true;
            string output=Environment.GetEnvironmentVariable("TOON_GPU_BUILD");
            if(string.IsNullOrEmpty(output)) throw new InvalidOperationException("TOON_GPU_BUILD is required");
            string scene=Environment.GetEnvironmentVariable("TOON_GPU_SCENE");
            if(string.IsNullOrEmpty(scene)) scene="Assets/_zProject/LookDev/ToonLookDev.unity";
            var options=new BuildPlayerOptions { scenes=new[]{scene}, locationPathName=output, target=BuildTarget.StandaloneWindows64, options=BuildOptions.Development };
            var report=BuildPipeline.BuildPlayer(options);
            Debug.Log("TOON GPU BUILD "+report.summary.result+" "+output);
            if(report.summary.result!=BuildResult.Succeeded) throw new InvalidOperationException("Benchmark build failed: "+report.summary.result);
        }
        finally { PlayerSettings.enableFrameTimingStats=previous; }
    }
}
