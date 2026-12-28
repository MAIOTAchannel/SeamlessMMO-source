using System;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>クライアント StarterTown だけへ DayNight の参照と専用材質を接続する。</summary>
public static class StarterTownDayNightInstaller
{
    public const string ClientStarterTownScenePath = "Assets/_Client/Scenes/StarterTown/StarterTown.unity";

    private const string MenuPath = "SeamlessMMO/Environment/Install StarterTown Day Night";
    private const string RootName = "DayNight";
    private const string MoonName = "Moon";
    private const string BounceLightName = "Soft_Sky_Bounce";
    private const string SkyShaderPath = "Assets/_Client/Scripts/DayNight/DayNightSkybox.shader";
    private const string SkyMaterialPath = "Assets/_Client/Scripts/DayNight/DayNightSky.mat";
    private const string ExistingSkyMaterialPath = "Assets/_Client/Scenes/StarterTown/SharedEnvironment/Revision/Materials/Sunny_Cumulus_Sky.mat";
    private const string CloudTextureProperty = "_CloudTex";

    [MenuItem(MenuPath)]
    public static void Install()
    {
        Scene scene = SceneManager.GetActiveScene();
        ValidateScene(scene);
        if (scene.GetRootGameObjects().Any(root => root.name == RootName || root.GetComponentInChildren<DayNightController>(true) != null))
            throw new InvalidOperationException("DayNight is already installed in the active StarterTown scene.");

        Light sun = RenderSettings.sun ?? throw new InvalidOperationException("RenderSettings.sun is required for DayNight installation.");
        Light bounceLight = FindSceneLight(scene, BounceLightName)
            ?? throw new InvalidOperationException($"Directional light '{BounceLightName}' was not found in the active scene.");
        Material skyMaterial = GetOrCreateSkyMaterial();

        int undoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName("Install StarterTown Day Night");
        try
        {
            GameObject root = new(RootName);
            Undo.RegisterCreatedObjectUndo(root, "Create DayNight root");
            DayNightController controller = Undo.AddComponent<DayNightController>(root);

            GameObject moonObject = new(MoonName);
            Undo.RegisterCreatedObjectUndo(moonObject, "Create Moon light");
            Undo.SetTransformParent(moonObject.transform, root.transform, "Parent Moon light");
            Light moon = Undo.AddComponent<Light>(moonObject);
            moon.type = LightType.Directional;
            moon.color = new Color(0.58f, 0.70f, 1f);
            moon.intensity = 0.28f;
            moon.bounceIntensity = 0.18f;
            moon.shadows = LightShadows.Soft;
            moon.enabled = false;

            Undo.RecordObject(controller, "Connect DayNight references");
            controller.SetInstallerReferences(sun, moon, bounceLight, skyMaterial);
            EditorUtility.SetDirty(controller);
            EditorSceneManager.MarkSceneDirty(scene);
            Selection.activeGameObject = root;
        }
        finally
        {
            Undo.CollapseUndoOperations(undoGroup);
        }
    }

    [MenuItem(MenuPath, true)]
    private static bool CanInstall()
    {
        Scene scene = SceneManager.GetActiveScene();
        return !EditorApplication.isPlayingOrWillChangePlaymode
            && scene.IsValid()
            && scene.path == ClientStarterTownScenePath
            && !scene.isDirty;
    }

    private static void ValidateScene(Scene scene)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Stop Play mode before installing DayNight.");
        if (!scene.IsValid() || scene.path != ClientStarterTownScenePath)
            throw new InvalidOperationException($"Open exactly '{ClientStarterTownScenePath}' before installing DayNight.");
        if (scene.isDirty)
            throw new InvalidOperationException("Save or revert unrelated active-scene changes before installing DayNight.");
    }

    private static Light FindSceneLight(Scene scene, string lightName)
    {
        return Resources.FindObjectsOfTypeAll<Light>()
            .FirstOrDefault(light => light.gameObject.scene == scene && light.name == lightName && light.type == LightType.Directional);
    }

    private static Material GetOrCreateSkyMaterial()
    {
        Material material = AssetDatabase.LoadAssetAtPath<Material>(SkyMaterialPath);
        if (material != null)
            return material;

        Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(SkyShaderPath)
            ?? throw new InvalidOperationException($"DayNight sky shader was not found at '{SkyShaderPath}'.");
        material = new Material(shader) { name = "DayNightSky" };
        Material existingSky = AssetDatabase.LoadAssetAtPath<Material>(ExistingSkyMaterialPath);
        if (existingSky != null && existingSky.HasProperty(CloudTextureProperty))
            material.SetTexture(CloudTextureProperty, existingSky.GetTexture(CloudTextureProperty));

        AssetDatabase.CreateAsset(material, SkyMaterialPath);
        AssetDatabase.SaveAssetIfDirty(material);
        return material;
    }
}
