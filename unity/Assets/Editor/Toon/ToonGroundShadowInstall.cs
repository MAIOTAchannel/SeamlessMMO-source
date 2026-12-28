using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// Applies overrides only to the project-owned character wrappers.
internal static class ToonGroundShadowInstall
{
    private const string MaterialPath = "Assets/_zProject/Materials/ToonBlobShadow.mat";
    private static readonly string[] Prefabs = {
        "Assets/_Shared/Prefab/Capsule.prefab",
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownHornRabbit.prefab",
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownSlime.prefab",
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownWildBoar.prefab"
    };

    public static void Apply()
    {
        var material = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);
        if (!material)
        {
            Shader shader = Shader.Find("Seamless/ToonBlobShadow");
            if (!shader) throw new InvalidOperationException("Missing ToonBlobShadow shader");
            material = new Material(shader) { name = "ToonBlobShadow" };
            AssetDatabase.CreateAsset(material, MaterialPath);
        }
        foreach (string path in Prefabs)
        {
            GameObject root = PrefabUtility.LoadPrefabContents(path);
            try
            {
                var renderers = root.GetComponentsInChildren<Renderer>(true);
                foreach (var renderer in renderers)
                {
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.receiveShadows = true;
                    foreach (Material m in renderer.sharedMaterials)
                        if (m && AssetDatabase.GetAssetPath(m).StartsWith("Assets/_zProject/", StringComparison.Ordinal) && m.HasProperty("_ShadowStrength"))
                        { m.SetFloat("_ShadowStrength", 1f); EditorUtility.SetDirty(m); }
                }
                var blob = root.GetComponent<ToonBlobShadow>() ?? root.AddComponent<ToonBlobShadow>();
                var serialized = new SerializedObject(blob);
                serialized.FindProperty("shadowMaterial").objectReferenceValue = material;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                if (!PrefabUtility.SaveAsPrefabAsset(root, path)) throw new InvalidOperationException("Failed to save " + path);
                Debug.Log("TOON GROUND SHADOW " + path + " renderers=" + renderers.Length);
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }
        AssetDatabase.SaveAssets();
    }
}
