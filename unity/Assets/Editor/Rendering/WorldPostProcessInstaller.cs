using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

/// <summary>
/// ワールドポストプロセス（HDR 大気・時間帯 4 フェーズ Volume リグ）のシーン設置および設定検証を行うエディタユーティリティ。
/// </summary>
public static class WorldPostProcessInstaller
{
    public const string PcPipelineAssetPath = "Assets/_zProject/Settings/PC_RPAsset.asset";
    public const string PcRendererAssetPath = "Assets/_zProject/Settings/PC_Renderer.asset";
    public const string MobileRendererAssetPath = "Assets/_zProject/Settings/Mobile_Renderer.asset";
    public const string AtmosphereShaderPath = "Assets/_zProject/Shaders/WorldAtmospherePostProcess.shader";

    public const string DaylightProfilePath = "Assets/_zProject/Resources/PostProcess/WorldPostProcess_Daylight.asset";
    public const string GoldenHourProfilePath = "Assets/_zProject/Resources/PostProcess/WorldPostProcess_GoldenHour.asset";
    public const string TwilightProfilePath = "Assets/_zProject/Resources/PostProcess/WorldPostProcess_Twilight.asset";
    public const string NightProfilePath = "Assets/_zProject/Resources/PostProcess/WorldPostProcess_Night.asset";

    private const string InstallMenuPath = "SeamlessMMO/Environment/Install World Post-Process Rig";
    private const string VerifyMenuPath = "SeamlessMMO/Environment/Verify World Post-Process Setup";
    private const string RootName = "World Post Process";

    [MenuItem(InstallMenuPath)]
    public static void InstallToActiveScene()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Stop Play mode before installing World Post Process.");

        Scene scene = SceneManager.GetActiveScene();
        if (!scene.IsValid())
            throw new InvalidOperationException("No valid active scene is open.");

        WorldPostProcessController existing = FindExistingController(scene);
        if (existing != null)
        {
            Selection.activeGameObject = existing.gameObject;
            Debug.Log($"[WorldPostProcess] Active scene already contains '{existing.name}'.", existing);
            return;
        }

        VolumeProfile daylight = LoadRequiredProfile(DaylightProfilePath);
        VolumeProfile goldenHour = LoadRequiredProfile(GoldenHourProfilePath);
        VolumeProfile twilight = LoadRequiredProfile(TwilightProfilePath);
        VolumeProfile night = LoadRequiredProfile(NightProfilePath);

        int undoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName("Install World Post-Process Rig");
        try
        {
            var root = new GameObject(RootName);
            SceneManager.MoveGameObjectToScene(root, scene);
            Undo.RegisterCreatedObjectUndo(root, "Create World Post Process root");

            WorldPostProcessController controller = Undo.AddComponent<WorldPostProcessController>(root);
            Undo.RecordObject(controller, "Configure World Post Process profiles");
            controller.ConfigureProfiles(daylight, goldenHour, twilight, night);
            controller.ResetEditorWeights();

            EditorUtility.SetDirty(controller);
            EditorSceneManager.MarkSceneDirty(scene);
            Selection.activeGameObject = root;
            Debug.Log($"[WorldPostProcess] Installed '{RootName}' into scene '{scene.name}'.", root);
        }
        finally
        {
            Undo.CollapseUndoOperations(undoGroup);
        }
    }

    [MenuItem(InstallMenuPath, true)]
    private static bool CanInstallToActiveScene()
    {
        Scene scene = SceneManager.GetActiveScene();
        return !EditorApplication.isPlayingOrWillChangePlaymode && scene.IsValid();
    }

    [MenuItem(VerifyMenuPath)]
    public static void VerifySetupMenu()
    {
        List<string> issues = CollectSetupIssues();
        if (issues.Count == 0)
        {
            Debug.Log("[WorldPostProcess] Verification passed: HDR grading, PC renderer feature, shader, and all 4 profiles are configured.");
            return;
        }

        Debug.LogError("[WorldPostProcess] Verification found issues:\n- " + string.Join("\n- ", issues));
    }

    public static List<string> CollectSetupIssues()
    {
        var issues = new List<string>();

        var pcPipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PcPipelineAssetPath);
        if (pcPipeline == null)
        {
            issues.Add($"Missing PC URP asset at '{PcPipelineAssetPath}'.");
        }
        else
        {
            if (pcPipeline.colorGradingMode != ColorGradingMode.HighDynamicRange)
                issues.Add($"PC_RPAsset colorGradingMode is '{pcPipeline.colorGradingMode}', expected HighDynamicRange.");
            if (!pcPipeline.supportsHDR)
                issues.Add("PC_RPAsset supportsHDR is disabled.");
        }

        var pcRenderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(PcRendererAssetPath);
        if (pcRenderer == null)
        {
            issues.Add($"Missing PC renderer asset at '{PcRendererAssetPath}'.");
        }
        else
        {
            WorldAtmospherePostProcessFeature feature = pcRenderer.rendererFeatures
                .OfType<WorldAtmospherePostProcessFeature>()
                .FirstOrDefault();
            if (feature == null)
            {
                issues.Add("PC_Renderer is missing WorldAtmospherePostProcessFeature.");
            }
            else
            {
                if (!feature.isActive)
                    issues.Add("WorldAtmospherePostProcessFeature on PC_Renderer is inactive.");

                var so = new SerializedObject(feature);
                SerializedProperty shaderProp = so.FindProperty("atmosphereShader");
                if (shaderProp == null || shaderProp.objectReferenceValue == null)
                    issues.Add("WorldAtmospherePostProcessFeature.atmosphereShader is unassigned.");
            }
        }

        var mobileRenderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(MobileRendererAssetPath);
        if (mobileRenderer != null && mobileRenderer.rendererFeatures.OfType<WorldAtmospherePostProcessFeature>().Any())
        {
            issues.Add("Mobile_Renderer should not contain WorldAtmospherePostProcessFeature.");
        }

        Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(AtmosphereShaderPath);
        if (shader == null)
            issues.Add($"Missing atmosphere shader at '{AtmosphereShaderPath}'.");

        ValidateProfile(DaylightProfilePath, requireTonemapping: true, issues);
        ValidateProfile(GoldenHourProfilePath, requireTonemapping: false, issues);
        ValidateProfile(TwilightProfilePath, requireTonemapping: false, issues);
        ValidateProfile(NightProfilePath, requireTonemapping: false, issues);

        return issues;
    }

    private static void ValidateProfile(string assetPath, bool requireTonemapping, List<string> issues)
    {
        VolumeProfile profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(assetPath);
        if (profile == null)
        {
            issues.Add($"Missing VolumeProfile at '{assetPath}'.");
            return;
        }

        if (profile.components == null || profile.components.Count == 0)
        {
            issues.Add($"VolumeProfile '{assetPath}' has no components.");
            return;
        }

        if (profile.components.Any(c => c == null))
            issues.Add($"VolumeProfile '{assetPath}' contains a null/missing component.");

        if (!profile.Has<WorldAtmosphereVolumeComponent>())
            issues.Add($"VolumeProfile '{assetPath}' is missing WorldAtmosphereVolumeComponent.");

        if (!profile.Has<Bloom>())
            issues.Add($"VolumeProfile '{assetPath}' is missing Bloom.");

        if (requireTonemapping && !profile.Has<Tonemapping>())
            issues.Add($"VolumeProfile '{assetPath}' is missing Tonemapping.");
    }

    private static VolumeProfile LoadRequiredProfile(string assetPath)
    {
        return AssetDatabase.LoadAssetAtPath<VolumeProfile>(assetPath)
            ?? throw new InvalidOperationException($"World post-process profile not found at '{assetPath}'.");
    }

    private static WorldPostProcessController FindExistingController(Scene scene)
    {
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            WorldPostProcessController existing = root.GetComponentInChildren<WorldPostProcessController>(true);
            if (existing != null)
                return existing;
        }
        return null;
    }
}
