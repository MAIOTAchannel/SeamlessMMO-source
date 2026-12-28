using System;
using System.IO;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public static class Phase16SunOrbitCapture
{
    public static void Capture()
    {
        EditorSceneManager.OpenScene("Assets/_Client/Scenes/StarterTown/StarterTown.unity", OpenSceneMode.Single);
        var clock = UnityEngine.Object.FindFirstObjectByType<DayNightController>();
        if (!clock) throw new Exception("DayNightController missing");
        var volumeObject = new GameObject("Capture night grade");
        var volume = volumeObject.AddComponent<Volume>(); volume.isGlobal = true; volume.priority = 30;
        volumeObject.AddComponent<ToonNightGradeVolume>().followDayNight = true;
        var go = new GameObject("Orbit capture camera");
        var camera = go.AddComponent<Camera>(); camera.fieldOfView = 60; camera.farClipPlane = 1000;
        camera.GetUniversalAdditionalCameraData().renderPostProcessing = true;
        camera.transform.position = new Vector3(-50, 120, 15);
        camera.transform.LookAt(new Vector3(-50, 15, 35));
        string output = Environment.GetEnvironmentVariable("PHASE16_OUT") ?? "P:/Temp/celshade-ref/out/phase16";
        Directory.CreateDirectory(output);
        foreach (float hour in new[] { 7.5f, 12f, 16.5f, 0f })
        {
            clock.SetPreviewHour(hour); clock.ApplyPreview();
            var rt = new RenderTexture(1280, 720, 24, RenderTextureFormat.DefaultHDR) { antiAliasing = 4 };
            camera.targetTexture = rt; camera.Render(); camera.Render(); RenderTexture.active = rt;
            var image = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            image.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0); image.Apply();
            File.WriteAllBytes(Path.Combine(output, "world_" + hour.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + ".png"), image.EncodeToPNG());
            var sample = DayNightCycle.SampleHour(hour);
            Debug.Log($"PHASE16 hour={hour} active={RenderSettings.sun.name} direction={-RenderSettings.sun.transform.forward} day={sample.Daylight} moon={sample.Moonlight} grade={Shader.GetGlobalFloat("_ToonNightGrade")}");
            camera.targetTexture = null; RenderTexture.active = null; rt.Release(); UnityEngine.Object.DestroyImmediate(rt); UnityEngine.Object.DestroyImmediate(image);
        }
        clock.StopPreview(); UnityEngine.Object.DestroyImmediate(go); UnityEngine.Object.DestroyImmediate(volumeObject);
        if (Environment.GetEnvironmentVariable("PHASE16_FACES") == "1") Phase15StarterFaceCapture.Capture();
    }
}
