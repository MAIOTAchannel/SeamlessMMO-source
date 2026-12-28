using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// A global grading switch tied to explicitly marked global Volumes, never to character materials.
[ExecuteAlways, RequireComponent(typeof(Volume)), DisallowMultipleComponent]
public sealed class ToonNightGradeVolume : MonoBehaviour
{
    public bool followDayNight;
#if !UNITY_SERVER
    private static readonly List<ToonNightGradeVolume> Active = new();
    private static readonly int Grade = Shader.PropertyToID("_ToonNightGrade");
    private Volume volume;
    private void OnEnable()
    {
        volume=GetComponent<Volume>();
        if (!Active.Contains(this)) Active.Add(this);
        RenderPipelineManager.beginCameraRendering -= Apply;
        RenderPipelineManager.beginCameraRendering += Apply;
    }
    private void OnDisable()
    {
        Active.Remove(this);
        if (Active.Count == 0) { RenderPipelineManager.beginCameraRendering -= Apply; Shader.SetGlobalFloat(Grade,0f); }
    }
    private static bool AllowedOnPlatform(bool mobile, bool followsDayNight) { return !mobile || !followsDayNight; }
    private static void Apply(ScriptableRenderContext context, Camera camera)
    {
        // Match URP: Default layer without camera data; Scene view mirrors MainCamera.
        var cameraData = camera.GetComponent<UniversalAdditionalCameraData>();
        if (!cameraData && camera.cameraType == CameraType.SceneView && Camera.main)
            cameraData = Camera.main.GetComponent<UniversalAdditionalCameraData>();
        int volumeMask = cameraData ? cameraData.volumeLayerMask.value : 1;
        float value=0, priority=float.NegativeInfinity;
        foreach (var entry in Active)
        {
            if (!entry || !AllowedOnPlatform(Application.isMobilePlatform, entry.followDayNight) || !entry.isActiveAndEnabled || !entry.volume || !entry.volume.enabled || !entry.volume.isGlobal || (volumeMask & (1<<entry.gameObject.layer))==0) continue;
            float weight=Mathf.Clamp01(entry.volume.weight);
            if (entry.followDayNight)
            {
                var clock=FindFirstObjectByType<DayNightController>();
                if (!clock) continue;
                float hour=Application.isPlaying ? clock.CurrentUtcHour : (clock.IsPreviewEnabled ? clock.PreviewHour : 12f);
                weight*=DayNightCycle.SampleHour(hour).Moonlight;
            }
            if (entry.volume.priority >= priority) { priority=entry.volume.priority; value=weight; }
        }
        Shader.SetGlobalFloat(Grade,value);
    }
#endif
}
