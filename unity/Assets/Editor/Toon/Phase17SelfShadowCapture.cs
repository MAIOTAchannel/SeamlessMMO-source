using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public static class Phase17SelfShadowCapture
{
    private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Set(ThirdPersonCamera orbit, string field, object value) =>
        typeof(ThirdPersonCamera).GetField(field, Flags).SetValue(orbit, value);

    private static void Save(Camera camera, string outDir, string name)
    {
        var rt = new RenderTexture(1024, 1024, 24, RenderTextureFormat.DefaultHDR) { antiAliasing = 4 };
        camera.targetTexture = rt;
        camera.Render();
        camera.Render();
        RenderTexture.active = rt;
        var image = new Texture2D(1024, 1024, TextureFormat.RGB24, false);
        image.ReadPixels(new Rect(0, 0, 1024, 1024), 0, 0);
        image.Apply();
        Directory.CreateDirectory(outDir);
        File.WriteAllBytes(Path.Combine(outDir, name + ".png"), image.EncodeToPNG());
        RenderTexture.active = null;
        camera.targetTexture = null;
        rt.Release();
        UnityEngine.Object.DestroyImmediate(rt);
        UnityEngine.Object.DestroyImmediate(image);
    }

    public static void Capture()
    {
        string outDir = Environment.GetEnvironmentVariable("PHASE17_OUT") ?? "P:/Temp/celshade-ref/out/phase17";
        var rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>("Assets/_zProject/Settings/PC_Renderer.asset");
        var feature = rendererData ? rendererData.rendererFeatures.OfType<ToonCharacterSelfShadowFeature>().FirstOrDefault() : null;
        if (!feature)
            throw new InvalidOperationException("ToonCharacterSelfShadowFeature missing on PC_Renderer.asset");
        Debug.Log($"PHASE17 PIPELINE quality={QualitySettings.GetQualityLevel()} ({QualitySettings.names[QualitySettings.GetQualityLevel()]}) rp={GraphicsSettings.currentRenderPipeline?.name} featureActive={feature.isActive}");

        EditorSceneManager.OpenScene("Assets/_Client/Scenes/StarterTown/StarterTown.unity", OpenSceneMode.Single);
        var clock = UnityEngine.Object.FindFirstObjectByType<DayNightController>();
        if (!clock) throw new InvalidOperationException("DayNightController missing");

        var root = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab"));
        foreach (var b in root.GetComponentsInChildren<MonoBehaviour>(true)) b.enabled = false;
        var animator = root.GetComponentInChildren<Animator>(true);
        var animPath = AssetDatabase.GUIDToAssetPath("3752ccb47c6e146498d7040afbc780c3");
        var clip = AssetDatabase.LoadAllAssetsAtPath(animPath).OfType<AnimationClip>().First(c => !c.name.StartsWith("__preview"));
        AnimationMode.StartAnimationMode();
        AnimationMode.BeginSampling();
        AnimationMode.SampleAnimationClip(animator.gameObject, clip, 0.7f);
        AnimationMode.EndSampling();

        var head = root.GetComponent<ToonFaceHeadDirection>();
        typeof(ToonFaceHeadDirection).GetMethod("OnEnable", Flags).Invoke(head, null);

        var camGo = new GameObject("Phase17 capture camera");
        var camera = camGo.AddComponent<Camera>();
        camera.farClipPlane = 1000;
        camera.GetUniversalAdditionalCameraData().renderPostProcessing = true;
        var orbit = camGo.AddComponent<ThirdPersonCamera>();
        typeof(ThirdPersonCamera).GetMethod("Awake", Flags).Invoke(orbit, null);
        orbit.SetTarget(root.transform);

        try
        {
            // 1. StarterTown noon: compare self-shadow OFF vs ON at 45 and 180 (face + full)
            clock.SetPreviewHour(12f);
            clock.ApplyPreview();
            var sunPos = new Vector3(-30f, 14.28f, 33f) + Vector3.up;
            var shadePos = new Vector3(-38f, 14.044f, 33f) + Vector3.up;

            foreach (bool enabled in new[] { false, true })
            {
                feature.SetActive(enabled);
                rendererData.SetDirty();
                string tag = enabled ? "on" : "off";

                foreach (int yaw in enabled ? new[] { 0, 45, 90, 180, 270 } : new[] { 45, 180 })
                {
                    root.transform.SetPositionAndRotation(sunPos, Quaternion.Euler(0, yaw, 0));
                    Physics.SyncTransforms();
                    foreach (bool close in new[] { true, false })
                    {
                        float distance = close ? 1.45f : 3.2f;
                        camera.fieldOfView = close ? 35f : 55f;
                        Set(orbit, "distance", distance);
                        Set(orbit, "currentDistance", distance);
                        Set(orbit, "yaw", (float)((yaw + 180) % 360));
                        Set(orbit, "pitch", 4f);
                        Set(orbit, "pivotInitialized", false);
                        typeof(ThirdPersonCamera).GetMethod("LateUpdate", Flags).Invoke(orbit, null);
                        Save(camera, outDir, $"noon_sun_{tag}_yaw{yaw}_{(close ? "face" : "full")}");
                    }
                }

                // Building shade check
                root.transform.SetPositionAndRotation(shadePos, Quaternion.Euler(0, 180, 0));
                Physics.SyncTransforms();
                camera.fieldOfView = 55f;
                Set(orbit, "distance", 3.2f);
                Set(orbit, "currentDistance", 3.2f);
                Set(orbit, "yaw", 0f);
                Set(orbit, "pitch", 4f);
                Set(orbit, "pivotInitialized", false);
                typeof(ThirdPersonCamera).GetMethod("LateUpdate", Flags).Invoke(orbit, null);
                Save(camera, outDir, $"noon_shade_{tag}_yaw180_full");
            }

            // 2. Morning (7.5) and Evening (16.5) with self-shadow ON
            feature.SetActive(true);
            rendererData.SetDirty();
            foreach (float hour in new[] { 7.5f, 16.5f })
            {
                clock.SetPreviewHour(hour);
                clock.ApplyPreview();
                root.transform.SetPositionAndRotation(sunPos, Quaternion.Euler(0, 180, 0));
                Physics.SyncTransforms();
                foreach (bool close in new[] { true, false })
                {
                    float distance = close ? 1.45f : 3.2f;
                    camera.fieldOfView = close ? 35f : 55f;
                    Set(orbit, "distance", distance);
                    Set(orbit, "currentDistance", distance);
                    Set(orbit, "yaw", 0f);
                    Set(orbit, "pitch", 4f);
                    Set(orbit, "pivotInitialized", false);
                    typeof(ThirdPersonCamera).GetMethod("LateUpdate", Flags).Invoke(orbit, null);
                    string hTag = hour.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                    Save(camera, outDir, $"hour{hTag}_sun_on_yaw180_{(close ? "face" : "full")}");
                }
            }

            clock.StopPreview();
            foreach (var m in ShaderUtil.GetShaderMessages(Shader.Find("Custom/ToonLit")))
                Debug.Log($"PHASE17 SHADER {m.severity} {m.message}");
        }
        finally
        {
            feature.SetActive(true);
            rendererData.SetDirty();
            typeof(ToonFaceHeadDirection).GetMethod("OnDisable", Flags).Invoke(head, null);
            AnimationMode.StopAnimationMode();
            UnityEngine.Object.DestroyImmediate(camGo);
            UnityEngine.Object.DestroyImmediate(root);
        }

        // 3. Night LookDev
        EditorSceneManager.OpenScene("Assets/_zProject/LookDev/ToonLookDev.unity", OpenSceneMode.Single);
        Shader.SetGlobalFloat("_ToonNightGrade", 1f);
        var nightPlayer = GameObject.Find("Unity-Chan");
        var nightCamera = Camera.main;
        var nightHead = nightPlayer.GetComponent<ToonFaceHeadDirection>();
        typeof(ToonFaceHeadDirection).GetMethod("OnEnable", Flags).Invoke(nightHead, null);
        try
        {
            feature.SetActive(false);
            rendererData.SetDirty();
            Save(nightCamera, outDir, "night_lookdev_off");
            feature.SetActive(true);
            rendererData.SetDirty();
            Save(nightCamera, outDir, "night_lookdev_on");
        }
        finally
        {
            typeof(ToonFaceHeadDirection).GetMethod("OnDisable", Flags).Invoke(nightHead, null);
            Shader.SetGlobalFloat("_ToonNightGrade", 0f);
        }
        Debug.Log("PHASE17 CAPTURE COMPLETE outDir=" + outDir);
    }
}
