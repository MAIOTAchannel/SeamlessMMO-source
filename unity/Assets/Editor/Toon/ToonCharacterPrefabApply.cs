using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

internal static class ToonCharacterPrefabApply
{
    private const string Player = "Assets/_Shared/Prefab/Capsule.prefab";
    private const string Converted = "Assets/_zProject/Materials/ConvertedToon/";
    private const string CreatureFolder = "Assets/_zProject/Materials/ConvertedCreatures";
    private static readonly string[] Creatures = {
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownHornRabbit.prefab",
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownSlime.prefab",
        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownWildBoar.prefab"
    };
    public static void Apply()
    {
        if (!AssetDatabase.IsValidFolder(CreatureFolder)) AssetDatabase.CreateFolder("Assets/_zProject/Materials", "ConvertedCreatures");
        var mapped = new Dictionary<Material, Material>();
        ApplyPrefab(Player, true, mapped);
        foreach (string path in Creatures) ApplyPrefab(path, false, mapped);
        Debug.Log("TOON PREFABS unique creature materials " + mapped.Count);
    }
    private static void ApplyPrefab(string path, bool player, Dictionary<Material, Material> mapped)
    {
        GameObject root = PrefabUtility.LoadPrefabContents(path);
        int slots = 0, excluded = 0;
        try
        {
            foreach (var renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var materials = renderer.sharedMaterials;
                var serialized = new SerializedObject(renderer);
                bool changed = false;
                for (int i = 0; i < materials.Length; i++)
                {
                    Material source = materials[i];
                    if (!source || !source.shader) continue;
                    if (source.shader.name != "Universal Render Pipeline/Lit" || (source.HasProperty("_Surface") && source.GetFloat("_Surface") > 0.5f)) { excluded++; continue; }
                    Material replacement;
                    if (player)
                    {
                        string dest = Converted + source.name + "_Character.mat";
                        replacement = AssetDatabase.LoadAssetAtPath<Material>(dest);
                        if (!replacement) throw new InvalidOperationException("Missing player material " + dest);
                    }
                    else if (!mapped.TryGetValue(source, out replacement))
                    {
                        string safeName = source.name;
                        foreach (char c in Path.GetInvalidFileNameChars()) safeName = safeName.Replace(c, '_');
                        string dest = AssetDatabase.GenerateUniqueAssetPath(CreatureFolder + "/" + safeName + "_Character.mat");
                        replacement = new Material(source) { shader = Shader.Find("Custom/ToonLit") };
                        foreach (string key in new[] { "_BaseMap", "_BumpMap", "_EmissionMap" })
                            if (source.HasProperty(key) && replacement.HasProperty(key)) { replacement.SetTexture(key, source.GetTexture(key)); replacement.SetTextureScale(key, source.GetTextureScale(key)); replacement.SetTextureOffset(key, source.GetTextureOffset(key)); }
                        foreach (string key in new[] { "_BaseColor", "_EmissionColor" }) if (source.HasProperty(key) && replacement.HasProperty(key)) replacement.SetColor(key, source.GetColor(key));
                        foreach (string key in new[] { "_BumpScale", "_Cutoff", "_Cull", "_AlphaClip" }) if (source.HasProperty(key) && replacement.HasProperty(key)) replacement.SetFloat(key, source.GetFloat(key));
                        foreach (string key in new[] { "_ALPHATEST_ON", "_NORMALMAP" }) if (source.IsKeywordEnabled(key)) replacement.EnableKeyword(key); else replacement.DisableKeyword(key);
                        ToonFinishing.ConfigureCharacter(replacement, source.name);
                        AssetDatabase.CreateAsset(replacement, dest);
                        mapped.Add(source, replacement);
                        Debug.Log("TOON CREATURE " + AssetDatabase.GetAssetPath(source) + " -> " + dest);
                    }
                    serialized.FindProperty("m_Materials").GetArrayElementAtIndex(i).objectReferenceValue = replacement;
                    slots++; changed = true;
                }
                if (changed) serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            if (!PrefabUtility.SaveAsPrefabAsset(root, path)) throw new InvalidOperationException("Failed to save " + path);
            Debug.Log("TOON PREFAB " + path + " converted slots=" + slots + " excluded slots=" + excluded);
        }
        finally { PrefabUtility.UnloadPrefabContents(root); }
    }
}
