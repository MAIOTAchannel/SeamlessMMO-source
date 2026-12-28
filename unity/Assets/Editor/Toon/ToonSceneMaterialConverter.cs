using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

// Prefab instances are excluded: Unity can expand a material-array edit to unrelated overrides.
internal static class ToonSceneMaterialConverter
{
    private const string Folder = "Assets/_zProject/Materials/ConvertedToon";
    private sealed class Slot { public Renderer Renderer; public int Index; public Material Source; public bool Character; }
    private sealed class Output { public Material Source; public bool Character; public Shader Shader; public string Path; public Material Copy; }
    [MenuItem("Tools/SeamlessMMO/Toon/Dry Run Loaded Scenes")] private static void DryRun() => Run(false);
    [MenuItem("Tools/SeamlessMMO/Toon/Convert Loaded Scenes")] private static void Convert() => Run(true);
    public static void DryRunGrassland() { EditorSceneManager.OpenScene("Assets/_Client/Scenes/Grassland.unity", OpenSceneMode.Single); Run(false); }

    private static void Run(bool apply)
    {
        var slots = new List<Slot>(); var outputs = new Dictionary<string, Output>(); var skipped = new Dictionary<string, int>();
        var renderers = new HashSet<Renderer>();
        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (!scene.IsValid() || !scene.isLoaded) continue;
            if (apply && (string.IsNullOrEmpty(scene.path) || !AssetDatabase.IsOpenForEdit(scene.path))) throw new InvalidOperationException("Scene is not editable: " + scene.path);
            foreach (GameObject root in scene.GetRootGameObjects()) foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                foreach (var pair in Enumerate(renderer.sharedMaterials))
                {
                    Material source = pair.Value; if (!source || !source.shader) continue;
                    string reason = null;
                    if (!(renderer is SkinnedMeshRenderer)) reason = "environment remains photoreal";
                    else if (PrefabUtility.IsPartOfPrefabInstance(renderer)) reason = "prefab instance";
                    else if (source.shader.name != "Universal Render Pipeline/Lit" && source.shader.name != "Universal Render Pipeline/Simple Lit") reason = source.shader.name;
                    else if (source.HasProperty("_Surface") && source.GetFloat("_Surface") > 0.5f) reason = "transparent";
                    if (reason != null) { skipped.TryGetValue(reason, out int n); skipped[reason] = n + 1; continue; }
                    if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string guid, out long localId) || string.IsNullOrEmpty(guid)) throw new InvalidOperationException("Material has no stable asset identity: " + source.name);
                    bool character = renderer is SkinnedMeshRenderer;
                    string key = guid + "_" + localId + (character ? "_Character" : "_Environment");
                    if (!outputs.ContainsKey(key))
                    {
                        Shader shader = Shader.Find(character ? "Custom/ToonLit" : "Custom/ToonEnvironment");
                        if (!shader) throw new InvalidOperationException("Missing toon shader");
                        string path = Folder + "/" + key + ".mat";
                        if (apply && (AssetDatabase.LoadMainAssetAtPath(path) || File.Exists(path))) throw new InvalidOperationException("Output already exists; refusing ambiguous reuse: " + path);
                        outputs.Add(key, new Output { Source = source, Character = character, Shader = shader, Path = path });
                    }
                    if (apply)
                    {
                        var check = new SerializedObject(renderer); var array = check.FindProperty("m_Materials");
                        if (array == null || pair.Key >= array.arraySize || array.GetArrayElementAtIndex(pair.Key).objectReferenceValue != source)
                            throw new InvalidOperationException("Invalid renderer material slot: " + renderer.name);
                    }
                    slots.Add(new Slot { Renderer = renderer, Index = pair.Key, Source = source, Character = character }); renderers.Add(renderer);
                }
            }
        }
        if (apply && !AssetDatabase.IsValidFolder("Assets/_zProject/Materials")) throw new InvalidOperationException("Missing output parent folder");
        if (apply && outputs.Count > 0 && !AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/_zProject/Shaders/ToonRamp.png")) throw new InvalidOperationException("Missing ramp texture");
        foreach (var item in skipped) Debug.Log("[Toon skipped] " + item.Key + ": " + item.Value);
        Debug.Log($"[Toon] {(apply ? "Plan" : "Dry run")}: {outputs.Count} source/category pairs, {renderers.Count} renderers, {slots.Count} slots; prefab instances are excluded.");
        if (!apply || slots.Count == 0) return;
        Undo.IncrementCurrentGroup(); int undoGroup = Undo.GetCurrentGroup(); Undo.SetCurrentGroupName("Convert scene materials to toon");
        try
        {
            if (!AssetDatabase.IsValidFolder(Folder) && string.IsNullOrEmpty(AssetDatabase.CreateFolder("Assets/_zProject/Materials", "ConvertedToon"))) throw new InvalidOperationException("Cannot create output folder");
            // Create every output before touching any scene renderer.
            foreach (Output output in outputs.Values)
            {
                output.Copy = CreateCopy(output.Source, output.Shader, output.Character, output.Path);
                Undo.RegisterCreatedObjectUndo(output.Copy, "Create toon material");
            }
            foreach (Slot slot in slots)
            {
                if (!slot.Renderer) throw new InvalidOperationException("Renderer disappeared after preflight");
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(slot.Source, out string guid, out long localId)) throw new InvalidOperationException("Source identity changed");
                string key = guid + "_" + localId + (slot.Character ? "_Character" : "_Environment");
                var serialized = new SerializedObject(slot.Renderer); var array = serialized.FindProperty("m_Materials");
                if (array == null || slot.Index >= array.arraySize || array.GetArrayElementAtIndex(slot.Index).objectReferenceValue != slot.Source) throw new InvalidOperationException("Renderer changed after preflight");
                array.GetArrayElementAtIndex(slot.Index).objectReferenceValue = outputs[key].Copy; serialized.ApplyModifiedProperties();
            }
            Undo.CollapseUndoOperations(undoGroup);
            Debug.Log("[Toon] Applied " + slots.Count + " slots; save modified scenes explicitly.");
        }
        catch { Undo.RevertAllDownToGroup(undoGroup); throw; }
    }
    private static IEnumerable<KeyValuePair<int, Material>> Enumerate(Material[] materials)
    {
        for (int i = 0; i < materials.Length; i++) yield return new KeyValuePair<int, Material>(i, materials[i]);
    }
    private static Material CreateCopy(Material source, Shader shader, bool character, string path)
    {
        var copy = new Material(source) { shader = shader };
        foreach (string property in new[] { "_BaseMap", "_BumpMap", "_EmissionMap" }) if (source.HasProperty(property) && copy.HasProperty(property)) { copy.SetTexture(property, source.GetTexture(property)); copy.SetTextureScale(property, source.GetTextureScale(property)); copy.SetTextureOffset(property, source.GetTextureOffset(property)); }
        foreach (string property in new[] { "_BaseColor", "_EmissionColor" }) if (source.HasProperty(property) && copy.HasProperty(property)) copy.SetColor(property, source.GetColor(property));
        foreach (string property in new[] { "_BumpScale", "_Cutoff", "_Cull", "_AlphaClip" }) if (source.HasProperty(property) && copy.HasProperty(property)) copy.SetFloat(property, source.GetFloat(property));
        foreach (string keyword in new[] { "_ALPHATEST_ON", "_NORMALMAP" }) if (source.IsKeywordEnabled(keyword)) copy.EnableKeyword(keyword); else copy.DisableKeyword(keyword);
        if (character) ToonFinishing.ConfigureCharacter(copy, source.name);
        AssetDatabase.CreateAsset(copy, path); return copy;
    }
}
