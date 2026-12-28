using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

#if !UNITY_SERVER
public sealed class WorldPostProcessTests
{
    [Test]
    public void SetupVerificationReportsNoIssuesAndShaderCompilesCleanly()
    {
        List<string> issues = WorldPostProcessInstaller.CollectSetupIssues();
        Assert.That(issues, Is.Empty, string.Join("\n", issues));

        Shader shader = Shader.Find(WorldAtmospherePostProcessFeature.DefaultShaderName);
        Assert.That(shader, Is.Not.Null);
        ShaderMessage[] messages = ShaderUtil.GetShaderMessages(shader);
        Assert.That(messages.Any(m => m.severity == ShaderCompilerMessageSeverity.Error), Is.False);
    }

    [Test]
    public void PcPipelineUsesHdrColorGradingAnd64BitBufferWhileMobileRemainsUnchanged()
    {
        var pcPipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(WorldPostProcessInstaller.PcPipelineAssetPath);
        var mobileRenderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(WorldPostProcessInstaller.MobileRendererAssetPath);
        Assert.That(pcPipeline, Is.Not.Null);
        Assert.That(mobileRenderer, Is.Not.Null);

        Assert.That(pcPipeline.supportsHDR, Is.True);
        Assert.That(pcPipeline.colorGradingMode, Is.EqualTo(ColorGradingMode.HighDynamicRange));
        Assert.That(pcPipeline.hdrColorBufferPrecision, Is.EqualTo(HDRColorBufferPrecision._64Bits));
        Assert.That(mobileRenderer.rendererFeatures.OfType<WorldAtmospherePostProcessFeature>().Any(), Is.False);
    }

    [Test]
    public void ResourcesLoadAllFourProfilesWithExpectedComponents()
    {
        string[] paths =
        {
            WorldPostProcessController.DaylightResourcePath,
            WorldPostProcessController.GoldenHourResourcePath,
            WorldPostProcessController.TwilightResourcePath,
            WorldPostProcessController.NightResourcePath,
        };

        foreach (string path in paths)
        {
            VolumeProfile profile = Resources.Load<VolumeProfile>(path);
            Assert.That(profile, Is.Not.Null, $"Expected Resources VolumeProfile at '{path}'.");
            Assert.That(profile.components.Any(c => c == null), Is.False, $"Profile '{path}' contains null component.");
            Assert.That(profile.Has<WorldAtmosphereVolumeComponent>(), Is.True, $"Profile '{path}' missing WorldAtmosphereVolumeComponent.");
            Assert.That(profile.Has<Bloom>(), Is.True, $"Profile '{path}' missing Bloom.");
            Assert.That(profile.Has<ScreenSpaceLensFlare>(), Is.True, $"Profile '{path}' missing ScreenSpaceLensFlare.");
            Assert.That(profile.Has<Vignette>(), Is.True, $"Profile '{path}' missing Vignette.");
        }

        VolumeProfile daylight = Resources.Load<VolumeProfile>(WorldPostProcessController.DaylightResourcePath);
        Assert.That(daylight.TryGet(out Tonemapping tonemapping), Is.True);
        Assert.That(tonemapping.mode.value, Is.EqualTo(TonemappingMode.Neutral));
        Assert.That(daylight.Has<ColorCurves>(), Is.True);
        Assert.That(daylight.Has<DepthOfField>(), Is.True);
        Assert.That(daylight.Has<ChromaticAberration>(), Is.True);
        Assert.That(daylight.Has<FilmGrain>(), Is.True);
        Assert.That(daylight.Has<MotionBlur>(), Is.True);
    }

    [Test]
    public void EvaluateWeightsProducesExpectedPeaksAcrossDayNightCycle()
    {
        WorldPostProcessWeights noon = WorldPostProcessController.EvaluateWeights(12f);
        Assert.That(noon.Daylight, Is.EqualTo(1f));
        Assert.That(noon.GoldenHour, Is.LessThan(0.01f));
        Assert.That(noon.Twilight, Is.LessThan(0.01f));
        Assert.That(noon.Night, Is.LessThan(0.01f));

        WorldPostProcessWeights sunset = WorldPostProcessController.EvaluateWeights(17.25f);
        Assert.That(sunset.GoldenHour, Is.GreaterThan(0.5f));
        Assert.That(sunset.Night, Is.LessThan(0.15f));

        WorldPostProcessWeights dusk = WorldPostProcessController.EvaluateWeights(18f);
        Assert.That(dusk.Twilight, Is.GreaterThan(0.5f));

        WorldPostProcessWeights midnight = WorldPostProcessController.EvaluateWeights(0f);
        Assert.That(midnight.Night, Is.GreaterThan(0.95f));
        Assert.That(midnight.GoldenHour, Is.LessThan(0.01f));
        Assert.That(midnight.Twilight, Is.LessThan(0.01f));

        for (float h = 0f; h < 24f; h += 0.5f)
        {
            WorldPostProcessWeights w = WorldPostProcessController.EvaluateWeights(h);
            Assert.That(w.Daylight, Is.InRange(0f, 1f));
            Assert.That(w.GoldenHour, Is.InRange(0f, 1f));
            Assert.That(w.Twilight, Is.InRange(0f, 1f));
            Assert.That(w.Night, Is.InRange(0f, 1f));
        }
    }

    [Test]
    public void IsAutoInstallSceneTargetsWorldScenesOnly()
    {
        Assert.That(WorldPostProcessController.IsAutoInstallScene("StarterTown"), Is.True);
        Assert.That(WorldPostProcessController.IsAutoInstallScene("Grassland"), Is.True);
        Assert.That(WorldPostProcessController.IsAutoInstallScene("AdventureTrailWorld"), Is.True);
        Assert.That(WorldPostProcessController.IsAutoInstallScene("HauntedVillage"), Is.True);
        Assert.That(WorldPostProcessController.IsAutoInstallScene("StartScene"), Is.False);
        Assert.That(WorldPostProcessController.IsAutoInstallScene("LoginScene"), Is.False);
        Assert.That(WorldPostProcessController.IsAutoInstallScene("ToonLookDev"), Is.False);
        Assert.That(WorldPostProcessController.IsAutoInstallScene(string.Empty), Is.False);
    }

    [Test]
    public void ControllerCreatesFourGlobalVolumesAndUpdatesWeightsByHour()
    {
        var go = new GameObject("WorldPostProcessTestRig");
        try
        {
            WorldPostProcessController controller = go.AddComponent<WorldPostProcessController>();
            controller.EnsureVolumes();

            Assert.That(controller.DaylightVolume, Is.Not.Null);
            Assert.That(controller.GoldenHourVolume, Is.Not.Null);
            Assert.That(controller.TwilightVolume, Is.Not.Null);
            Assert.That(controller.NightVolume, Is.Not.Null);

            Assert.That(controller.DaylightVolume.isGlobal, Is.True);
            Assert.That(controller.DaylightVolume.priority, Is.EqualTo(WorldPostProcessController.DaylightPriority));
            Assert.That(controller.NightVolume.priority, Is.EqualTo(WorldPostProcessController.NightPriority));
            Assert.That(controller.DaylightVolume.GetComponent<ToonMobileVolumeGuard>(), Is.Not.Null);

            controller.ApplyHour(0f);
            Assert.That(controller.NightVolume.weight, Is.GreaterThan(0.95f));

            controller.ResetEditorWeights();
            Assert.That(controller.DaylightVolume.weight, Is.EqualTo(1f));
            Assert.That(controller.GoldenHourVolume.weight, Is.EqualTo(0f));
            Assert.That(controller.TwilightVolume.weight, Is.EqualTo(0f));
            Assert.That(controller.NightVolume.weight, Is.EqualTo(0f));
        }
        finally
        {
            Object.DestroyImmediate(go);
        }
    }

    [Test]
    public void WorldAtmosphereComponentIsActiveReflectsEffectIntensities()
    {
        WorldAtmosphereVolumeComponent component = ScriptableObject.CreateInstance<WorldAtmosphereVolumeComponent>();
        try
        {
            Assert.That(component.IsActive(), Is.False);

            component.aerialIntensity.Override(0.5f);
            Assert.That(component.IsActive(), Is.True);

            component.aerialIntensity.Override(0f);
            component.sunShaftsIntensity.Override(0.3f);
            Assert.That(component.IsActive(), Is.True);

            component.sunShaftsIntensity.Override(0f);
            component.clarityIntensity.Override(0.1f);
            Assert.That(component.IsActive(), Is.True);

            component.clarityIntensity.Override(0f);
            Assert.That(component.IsActive(), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(component);
        }
    }

    [Test]
    public void ComputeSunScreenProjectionFadesOutBehindCameraAndBelowHorizon()
    {
        Matrix4x4 view = Matrix4x4.LookAt(Vector3.zero, Vector3.forward, Vector3.up).inverse;
        // Unity camera view matrix looks down -Z in view space
        view.SetRow(2, -view.GetRow(2));
        Matrix4x4 proj = Matrix4x4.Perspective(60f, 16f / 9f, 0.3f, 1000f);

        Vector3 forwardSun = new Vector3(0f, 0.35f, 0.94f).normalized;
        float visible = WorldAtmospherePostProcessFeature.ComputeSunScreenProjection(
            Vector3.zero, Vector3.forward, view, proj, forwardSun, out Vector2 sunUv);
        Assert.That(visible, Is.GreaterThan(0.7f));
        Assert.That(sunUv.x, Is.EqualTo(0.5f).Within(0.05f));
        Assert.That(sunUv.y, Is.GreaterThan(0.5f));

        Vector3 behindSun = new Vector3(0f, 0.35f, -0.94f).normalized;
        float behindVisibility = WorldAtmospherePostProcessFeature.ComputeSunScreenProjection(
            Vector3.zero, Vector3.forward, view, proj, behindSun, out _);
        Assert.That(behindVisibility, Is.EqualTo(0f));

        Vector3 belowHorizonSun = new Vector3(0f, -0.25f, 0.97f).normalized;
        float belowVisibility = WorldAtmospherePostProcessFeature.ComputeSunScreenProjection(
            Vector3.zero, Vector3.forward, view, proj, belowHorizonSun, out _);
        Assert.That(belowVisibility, Is.EqualTo(0f));
    }
}
#endif
