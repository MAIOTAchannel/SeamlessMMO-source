using System;
using System.Reflection;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;

public class ToonNightGradeVolumeTests
{
    private GameObject volumeObject, cameraObject;
    private ToonNightGradeVolume marker;
    private Camera camera;
    [SetUp] public void SetUp()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,NewSceneMode.Single);
        volumeObject=new GameObject("Test night volume"); marker=volumeObject.AddComponent<ToonNightGradeVolume>();
        var volume=volumeObject.GetComponent("Volume");
        volume.GetType().GetProperty("isGlobal").SetValue(volume,true);
        cameraObject=new GameObject("Test camera"); camera=cameraObject.AddComponent<Camera>();
    }
    [TearDown] public void TearDown()
    {
        UnityEngine.Object.DestroyImmediate(volumeObject); UnityEngine.Object.DestroyImmediate(cameraObject);
        foreach(var clock in UnityEngine.Object.FindObjectsByType<DayNightController>(FindObjectsSortMode.None)) UnityEngine.Object.DestroyImmediate(clock.gameObject);
        Shader.SetGlobalFloat("_ToonNightGrade",0);
    }
    private void Apply()
    {
        var method=typeof(ToonNightGradeVolume).GetMethod("Apply",BindingFlags.Static|BindingFlags.NonPublic);
        method.Invoke(null,new[]{Activator.CreateInstance(method.GetParameters()[0].ParameterType),(object)camera});
    }
    [Test] public void MarkedGlobalVolumeAndDisabledVolume()
    {
        Apply(); Assert.That(Shader.GetGlobalFloat("_ToonNightGrade"),Is.EqualTo(1f).Within(0.001f));
        marker.enabled=false; Assert.That(Shader.GetGlobalFloat("_ToonNightGrade"),Is.EqualTo(0f).Within(0.001f));
    }
    [Test] public void DayNightVolumeUsesPreviewHour()
    {
        marker.followDayNight=true; var clockObject=new GameObject("Test day night"); var clock=clockObject.AddComponent<DayNightController>();
        clock.SetPreviewHour(12); clock.ApplyPreview(); Apply(); Assert.That(Shader.GetGlobalFloat("_ToonNightGrade"),Is.EqualTo(0f).Within(0.001f));
        clock.SetPreviewHour(0); clock.ApplyPreview(); Apply(); Assert.That(Shader.GetGlobalFloat("_ToonNightGrade"),Is.EqualTo(1f).Within(0.001f));
    }
    private void RenderWithVolumeMask(int? mask)
    {
        if (mask.HasValue)
        {
            var type = Type.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime", true);
            var data = cameraObject.AddComponent(type);
            type.GetProperty("volumeLayerMask").SetValue(data, (LayerMask)mask.Value);
        }
        var target = new RenderTexture(16, 16, 24);
        try
        {
            camera.targetTexture = target;
            Shader.SetGlobalFloat("_ToonNightGrade", -1f);
            camera.Render();
        }
        finally
        {
            camera.targetTexture = null;
            target.Release();
            UnityEngine.Object.DestroyImmediate(target);
        }
    }
    [Test] public void RenderVolumeMaskNothingExcludesVisibleVolume()
    {
        camera.cullingMask = ~0;
        RenderWithVolumeMask(0);
        Assert.That(Shader.GetGlobalFloat("_ToonNightGrade"), Is.EqualTo(0f).Within(0.001f));
    }
    [Test] public void RenderVolumeMaskIncludesLayerExcludedFromCulling()
    {
        volumeObject.layer = 8;
        camera.cullingMask = ~(1 << 8);
        RenderWithVolumeMask(1 << 8);
        Assert.That(Shader.GetGlobalFloat("_ToonNightGrade"), Is.EqualTo(1f).Within(0.001f));
    }
    [Test] public void RenderWithoutAdditionalDataDefaultsToDefaultVolumeLayer()
    {
        camera.cullingMask = 0;
        RenderWithVolumeMask(null);
        Assert.That(Shader.GetGlobalFloat("_ToonNightGrade"), Is.EqualTo(1f).Within(0.001f));
    }
    [Test] public void MobileDisablesStarterTownVolumes()
    {
        var method=typeof(ToonNightGradeVolume).GetMethod("AllowedOnPlatform",BindingFlags.Static|BindingFlags.NonPublic);
        Assert.That((bool)method.Invoke(null,new object[]{true,true}),Is.False);
        Assert.That((bool)method.Invoke(null,new object[]{false,true}),Is.True);
        Assert.That((bool)method.Invoke(null,new object[]{true,false}),Is.True);
        var neutral=new GameObject("Neutral");
        try {
            var guard=neutral.AddComponent<ToonMobileVolumeGuard>();
            var volume=neutral.GetComponent("Volume");
            typeof(ToonMobileVolumeGuard).GetMethod("Apply",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(guard,new object[]{true});
            Assert.That((bool)volume.GetType().GetProperty("enabled").GetValue(volume),Is.False);
        } finally { UnityEngine.Object.DestroyImmediate(neutral); }
    }
}
